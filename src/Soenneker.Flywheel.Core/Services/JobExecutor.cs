using System.Diagnostics;
using Soenneker.Flywheel.Core.Stores.Librarian;
using System.Collections.Frozen;
using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Core.Stores.Abstract;
using Soenneker.Flywheel.Core.Services.Abstract;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Soenneker.Flywheel.Core.Logging;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Flywheel.Core.Options;

namespace Soenneker.Flywheel.Core.Services;

public sealed class JobExecutor(IJobStore store, IServiceScopeFactory scopes, IEnumerable<IJobInvoker> invokers,
    FlywheelOptions options, ILogger<JobExecutor> logger, JobLogCapture? logCapture = null, IJobLogStore? logStore = null,
    JobProgress? progress = null) : IJobExecutor
{
    private readonly Dictionary<string, IJobInvoker> _invokers = invokers.ToDictionary(x => x.Name, StringComparer.Ordinal);
    private readonly JobProgress _progress = progress ?? new JobProgress(store);
    private IReadOnlySet<string>? _jobNames;

    public Task<bool> RunOnce(CancellationToken cancellationToken) => RunOnceCore("default", null, cancellationToken, cancellationToken);
    public Task<bool> RunOnce(Action onClaimed, CancellationToken cancellationToken) => RunOnceCore("default", onClaimed, cancellationToken, cancellationToken);
    public Task<bool> RunOnce(Action onClaimed, CancellationToken claimingToken, CancellationToken executionToken) =>
        RunOnceCore("default", onClaimed, claimingToken, executionToken);

    public Task<bool> RunOnce(string pool, Action onClaimed, CancellationToken claimingToken, CancellationToken executionToken) =>
        RunOnceCore(pool, onClaimed, claimingToken, executionToken);

    private async Task<bool> RunOnceCore(string pool, Action? onClaimed, CancellationToken claimingToken, CancellationToken executionToken)
    {
        if (store is not IWorkerJobStore workerStore)
            throw new NotSupportedException("Flywheel workers require IWorkerJobStore for handler eligibility and interrupted execution recovery.");
        if (_invokers.Count == 0) return false;
        long claimedAt = Stopwatch.GetTimestamp();
        JobLease? lease;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(claimingToken))
        {
            deadline.CancelAfter(options.GetStorageOperationTimeout());
            lease = await workerStore.ClaimForWorker(options.NodeId, options.LeaseDuration, options.ApplicationVersion,
                _jobNames ?? LazyInitializer.EnsureInitialized(ref _jobNames, () => _invokers.Keys.ToFrozenSet(StringComparer.Ordinal)), pool, deadline.Token);
        }
        if (lease is null) return false;
        onClaimed?.Invoke();
        await ExecuteLease(lease, workerStore, executionToken, claimedAt);
        return true;
    }

    private async Task ExecuteLease(JobLease lease, IWorkerJobStore workerStore, CancellationToken cancellationToken, long confirmedAt)
    {
        using var timeout = new CancellationTokenSource(lease.Job.Policy.Timeout);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        // Keep the handler token separate: a throwing or blocked cancellation callback must not block the watchdog.
        var execution = new CancellationTokenSource();
        using var cancellationRegistration = stop.Token.UnsafeRegister(state => { _ = CancelExecution(); }, null);
        using var renewal = new CancellationTokenSource();
        var lost = 0;
        var cancelled = 0;
        var unresponsive = false;
        var interrupted = false;
        DateTimeOffset? lastRenewedAt = null;
        JobOutcome outcome = Communication.Enums.JobOutcome.Succeeded;
        string? error = null;
        JobLogCapture.Session? logSession = logCapture is not null && logStore is not null ? logCapture.Begin(lease, logStore) : null;
        logSession?.Write("Information", "Flywheel", $"Starting attempt {lease.Job.Attempt} on server {options.NodeId}; timeout {lease.Job.Policy.Timeout}.");
        if (lease.Job.Attempt > 1) logSession?.Write("Information", "Flywheel", $"Retrying with attempt {lease.Job.Attempt} on server {options.NodeId}.");
        Task renewTask = Renew();
        // The invocation owns its scope until it actually exits, even when cancellation is ignored.
        Task invocation = Task.Run(async () =>
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            using IDisposable progressScope = _progress.Begin(lease);
            execution.Token.ThrowIfCancellationRequested();
            await _invokers[lease.Job.Name].Invoke(scope.ServiceProvider, lease.Job.Payload, execution.Token);
            execution.Token.ThrowIfCancellationRequested();
        }, CancellationToken.None);
        try
        {
            Task stopRequested = Task.Delay(Timeout.InfiniteTimeSpan, stop.Token);
            if (await Task.WhenAny(invocation, stopRequested) != invocation)
            {
                try { await invocation.WaitAsync(options.CancellationGracePeriod); }
                catch (TimeoutException) when (!invocation.IsCompleted)
                {
                    unresponsive = true;
                    error = $"Handler did not stop within {options.CancellationGracePeriod} of cancellation; execution remains owned until the handler exits.";
                    outcome = Communication.Enums.JobOutcome.Failed;
                    logger.LogCritical("Job {JobId} ignored cancellation; retaining its lease, worker slot and scope until the handler exits", lease.Job.Id);
                    logSession?.Write("Critical", "Flywheel", error);
                    // A terminal state would enable Run again and release distributed concurrency while user code is still live.
                    // Renewal continues during this wait; host shutdown remains bounded by HostOptions.ShutdownTimeout.
                    try { await invocation; }
                    catch (Exception ex) { logger.LogWarning(ex, "Unresponsive job {JobId} eventually exited", lease.Job.Id); }
                }
            }
            else await invocation;
        }
        catch (Exception ex)
        {
            outcome = Communication.Enums.JobOutcome.Failed;
            interrupted = ex is OperationCanceledException && cancellationToken.IsCancellationRequested &&
                !timeout.IsCancellationRequested && Volatile.Read(ref cancelled) == 0 && Volatile.Read(ref lost) == 0;
            error = ex is not OperationCanceledException ? $"{ex.GetType().Name}: {ex.Message}"
                : Volatile.Read(ref cancelled) != 0 ? "Cancellation requested"
                : Volatile.Read(ref lost) != 0 ? "Execution stopped because its lease was lost"
                : interrupted ? "Execution interrupted by worker shutdown"
                : timeout.IsCancellationRequested ? $"Execution exceeded its configured timeout ({lease.Job.Policy.Timeout})"
                : "A handler or dependency cancelled an operation before the job timeout";
            for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
                logSession?.Write("Warning", "Flywheel", $"{cause.GetType().FullName}: {cause.Message}\n{cause.StackTrace}");
            logger.LogWarning(ex, "Job {JobId} attempt {Attempt} stopped: {Error}", lease.Job.Id, lease.Job.Attempt, error);
        }
        finally
        {
            logSession?.Write("Information", "Flywheel", unresponsive ? error! : $"Handler finished: {outcome.Name}." + (error is null ? "" : $" {error}"));
            if (logSession is not null) await logSession.DisposeAsync();
            await renewal.CancelAsync();
            await renewTask;
            await cancellationRegistration.DisposeAsync();
            execution.Dispose();
        }
        if (Volatile.Read(ref lost) == 0)
        {
            if (Volatile.Read(ref cancelled) != 0) outcome = Communication.Enums.JobOutcome.Cancelled;
            using var commit = new CancellationTokenSource(options.LeaseDuration / 3);
            bool committed;
            while (true)
            {
                try
                {
                    committed = unresponsive ? await workerStore.Quarantine(lease, error!, commit.Token)
                        : interrupted ? await workerStore.Interrupt(lease, error!, commit.Token)
                        : await store.Finish(lease, outcome, error, lease.Job.Policy.RetryDelay(lease.Job.FailureCount + 1, Random.Shared.NextDouble()), commit.Token);
                    break;
                }
                catch (Exception ex) when (store.IsTransientFailure(ex) && !commit.IsCancellationRequested)
                {
                    // The acknowledgement may have been lost. A second write is fenced by the original generation.
                    await Task.Delay(TimeSpan.FromMilliseconds(50), commit.Token);
                    JobRecord? current;
                    try { current = await store.Get(lease.Job.Id, commit.Token); }
                    catch (Exception readError) when (store.IsTransientFailure(readError) && !commit.IsCancellationRequested) { continue; }
                    if (current?.Token != lease.Token || current.Version != lease.Version)
                    {
                        logger.LogWarning("Commit acknowledgement for job {JobId} was lost; current state {State}, version {Version}",
                            lease.Job.Id, current?.State, current?.Version);
                        return;
                    }
                }
            }
            if (!committed) logger.LogWarning("Job {JobId} outcome was rejected because its lease is no longer owned", lease.Job.Id);
        }

        async Task CancelExecution()
        {
            try { await execution.CancelAsync(); }
            catch (Exception ex) { logger.LogWarning(ex, "Job {JobId} cancellation callback failed", lease.Job.Id); }
        }
        async Task Renew()
        {
            try
            {
                // Spread leases claimed together across timer ticks. Only advance the first
                // renewal, keeping subsequent intervals and the confirmed lease budget intact.
                TimeSpan interval = options.LeaseDuration / 3;
                int spreadTicks = (int)Math.Min(interval.Ticks / 4, 250 * TimeSpan.TicksPerMillisecond);
                TimeSpan next = interval - TimeSpan.FromTicks(Random.Shared.Next(spreadTicks + 1));
                while (true)
                {
                    TimeSpan delay = next - Stopwatch.GetElapsedTime(confirmedAt);
                    next = interval;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, renewal.Token);
                    LeaseStatus status;
                    Task<LeaseStatus>? pending = null;
                    long sentAt = 0;
                    while (true)
                    {
                        TimeSpan remaining = options.LeaseDuration - Stopwatch.GetElapsedTime(confirmedAt) - interval / 6;
                        FlywheelStorageMetrics.LeaseHeadroom.Record(remaining.TotalMilliseconds);
                        if (remaining <= TimeSpan.Zero) throw new TimeoutException("Lease renewal did not complete within the remaining confirmed lease budget.");
                        if (pending is null) sentAt = Stopwatch.GetTimestamp();
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(renewal.Token);
                        deadline.CancelAfter(remaining < interval ? remaining : interval);
                        try
                        {
                            pending ??= store.Renew(lease, options.LeaseDuration, deadline.Token);
                            status = await pending.WaitAsync(deadline.Token);
                            confirmedAt = sentAt;
                            break;
                        }
                        catch (Exception ex) when (store.IsTransientFailure(ex) && !renewal.IsCancellationRequested)
                        {
                            if (pending?.IsCompleted == true) pending = null;
                            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(remaining.TotalMilliseconds / 4, 1, 100)), renewal.Token);
                        }
                    }
                    if (status == Communication.Enums.LeaseStatus.Lost)
                    {
                        Interlocked.Exchange(ref lost, 1);
                        await stop.CancelAsync();
                        await ReportLeaseLoss("Storage rejected renewal because the lease expired or is no longer owned.", null);
                        return;
                    }
                    lastRenewedAt = DateTimeOffset.UtcNow;
                    if (status == Communication.Enums.LeaseStatus.CancellationRequested)
                    {
                        Interlocked.Exchange(ref cancelled, 1);
                        await stop.CancelAsync();
                    }
                }
            }
            catch (OperationCanceledException) when (renewal.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref lost, 1);
                await stop.CancelAsync();
                await ReportLeaseLoss(ex is OperationCanceledException
                    ? $"Lease renewal did not complete within its {options.LeaseDuration / 3} deadline."
                    : $"Lease renewal failed: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }

        async Task ReportLeaseLoss(string reason, Exception? exception)
        {
            reason = reason[..Math.Min(reason.Length, 1024)];
            logger.LogWarning(exception,
                "Lease renewal failed for {JobId}, attempt {Attempt}, server {NodeId}, lease version {LeaseVersion}. Last successful renewal observed at {LastRenewedAt}; claimed deadline {ClaimedLeaseUntil}. {Reason}",
                lease.Job.Id, lease.Job.Attempt, options.NodeId, lease.Version, lastRenewedAt,
                lease.Job.LeaseUntil, reason);
            logSession?.Write("Warning", "Flywheel", reason);
            if (store is not IJobLeaseDiagnosticsStore diagnostics) return;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                bool recorded = await diagnostics.RecordLeaseLoss(lease, reason, deadline.Token).WaitAsync(deadline.Token);
                if (!recorded)
                    logger.LogWarning("Lease diagnostics for {JobId}, attempt {Attempt}, server {NodeId} were not saved because the lease generation changed",
                        lease.Job.Id, lease.Job.Attempt, options.NodeId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not persist lease diagnostics for {JobId}, attempt {Attempt}, server {NodeId}",
                    lease.Job.Id, lease.Job.Attempt, options.NodeId);
            }
        }
    }
}
