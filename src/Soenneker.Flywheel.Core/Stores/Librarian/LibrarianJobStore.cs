using Soenneker.Extensions.ValueTask;
using Soenneker.Librarian.Abstractions;
using Soenneker.Asyncs.Locks;
using System.Text.Json;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Communication.Requests;
using Soenneker.Flywheel.Communication.Responses;
using Soenneker.Flywheel.Core.Stores.Abstract;
using Soenneker.Flywheel.Core.Services.Abstract;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore : IJobStore, IWorkerJobStore, IJobLeaseDiagnosticsStore, IJobDebounceCoordinator, IVersionedJobStore, IJobChangeFeed, ICronJobStore,
    IJobChainStore, IJobWorkflowStore, IJobDefinitionStore, IJobQueueStore, IMethodPolicyStore, INodeStore, IJobLogStore, IJobProgressStore, IServerStore,
    IManualJobStore, IJobScheduleStore, IRecurringJobCountStore, IRecurringJobRunner, IJobRunningCountStore, IJobFailedCountStore, IJobSucceededCountStore,
    IJobHistoryStore, IJobLiveActivityStore, IJobSearchHistoryStore, IJobTimeRangeSearchStore, IJobStatusSearchStore, IJobLiveActivitySampler, IAsyncDisposable
{
    // Each lane isolates its optimistic read/write state. Provider conditions fence commits across lanes and hosts.
    private readonly StoreLane _normal = new();
    private readonly StoreLane _completions = new();
    private readonly StoreLane _renewals = new(renewalOnly: true);
    private readonly StoreLane?[] _renewalLanes = new StoreLane?[16];
    protected virtual bool SupportsConcurrentRenewals => false;
    private readonly StoreLane _readers = new();
    private readonly StoreLane _heartbeats = new();
    private readonly AsyncLocal<LibrarianSession?> _session = new();
    private LibrarianSession Session => _session.Value!;
    private LibrarianTable<string, string> _payloads => Session.Payloads;
    private LibrarianTable<string, JoinState> _joins => Session.Joins;
    private LibrarianTable<string, JobRecord> _jobs => Session.Jobs;
    private LibrarianTable<string, string> _dedupe => Session.Dedupe;
    private LibrarianTable<VersionKey, string> _versions => Session.Versions;
    private LibrarianTable<string, MethodPolicy> _policies => Session.Policies;
    private LibrarianTable<string, Rate> _rates => Session.Rates;
    private LibrarianTable<string, DispatchCandidate> _dispatch => Session.Dispatch;
    private LibrarianTable<string, RunningEntry> _running => Session.Running;
    private LibrarianTable<string, OutstandingScheduleExecution> _scheduleExecutions => Session.ScheduleExecutions;
    private LibrarianTable<string, long> _partitionTurns => Session.PartitionTurns;
    private LibrarianTable<string, string> _chainMembership => Session.ChainMembership;
    private LibrarianTable<string, long> _instanceChecks => Session.InstanceChecks;
    private static readonly TimeSpan InstanceGracePeriod = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _time;
    private readonly bool _retainCompletedJobs;

    /// <summary>Enables bounded nested-property queries for providers that execute them on the server.</summary>
    protected virtual bool UseServerQueries => false;

    protected LibrarianJobStore(ILibrarianDatabase database, TimeSpan? historyRetention = null,
        bool retainCompletedJobs = true, TimeProvider? timeProvider = null, bool ownsDatabase = false,
        Func<CancellationToken, ValueTask<long>>? clock = null, TimeSpan? operationTimeout = null)
    {
        _changeFeed = new SharedJobChangeFeed(PollChanges);
        _database = database ?? throw new ArgumentNullException(nameof(database));
        HistoryRetention = historyRetention ?? TimeSpan.FromDays(1);
        if (HistoryRetention < TimeSpan.FromMinutes(5) || HistoryRetention > TimeSpan.FromDays(365))
            throw new ArgumentOutOfRangeException(nameof(historyRetention));
        _retainCompletedJobs = retainCompletedJobs;
        _time = timeProvider ?? TimeProvider.System;
        _clock = clock ?? (_ => ValueTask.FromResult(_time.GetUtcNow().ToUnixTimeMilliseconds()));
        _ownsDatabase = ownsDatabase;
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(5);
        if (_operationTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(operationTimeout));
        LibrarianSession state = _normal.State;
        _claimControlIds = ["format", state.Dispatch.Name, state.Jobs.Name, state.Running.Name, state.PartitionTurns.Name];
        _finishControlIds = ["format", state.Dispatch.Name, state.Running.Name];
        _sampleControlIds = ["format", "revision", state.Live.Name, state.Samples.Name, state.Jobs.Name];
        _controlIds = ["format", "revision", .. _normal.State.Tables.Select(table => table.Name)];
    }

    public virtual bool IsTransientFailure(Exception error) => IJobStore.IsTransientStorageFailure(error);

    public TimeSpan HistoryRetention { get; }

    private static void ValidateId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id.Length > 200) throw new ArgumentOutOfRangeException(nameof(id));
    }

    private static long Duration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromMilliseconds(1) || duration > TimeSpan.FromDays(365))
            throw new ArgumentOutOfRangeException(nameof(duration));
        return (long)duration.TotalMilliseconds;
    }

    private static bool Terminal(JobState state) =>
        state == JobState.Succeeded || state == JobState.Cancelled || state == JobState.DeadLettered;

    // Job IDs are bounded to 200 characters, so this includes every ID at the inclusive millisecond boundary.
    private static string ScheduledUpperBound(long now) => now.ToString("D19", System.Globalization.CultureInfo.InvariantCulture) + ":\uffff";

    private static JobRecord Create(EnqueueRequest request)
    {
        request.Policy.Validate();
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200 || request.Payload.Length > 262144 ||
            request.Description?.Length > 500 || request.Delay < TimeSpan.Zero || request.Delay > TimeSpan.FromDays(365) ||
            request.IdempotencyKey?.Length > 256)
            throw new ArgumentException("Invalid job name, payload, delay or idempotency key.");
        using JsonDocument parsed = JsonDocument.Parse(request.Payload);
        return new JobRecord { Id = Guid.NewGuid().ToString("N"), Name = request.Name, Payload = request.Payload,
            Description = request.Description, Policy = request.Policy };
    }

    private async Task Save(JobRecord job, long now, JobRecord? previous)
    {
        bool transition = previous is null || previous.State != job.State;
        long rank = transition && job.State == JobState.Scheduled ? await _metadata.Get("queueBack") : job.QueueRank;
        if (job.Payload.Length != 0) await _payloads.Set(job.Id, job.Payload);
        job = job with
        {
            QueueRank = rank, UpdatedAt = now, Payload = "",
            CompletedAt = Terminal(job.State) ? transition ? now : job.CompletedAt : 0
        };
        await _jobs.Set(job.Id, job).NoSync();
        if (job.TargetNodeId is not null)
        {
            if (Terminal(job.State)) await _instanceChecks.Remove(job.Id).NoSync();
            else if (previous is null || Terminal(previous.State))
                await _instanceChecks.Set(job.Id, now + (long)InstanceGracePeriod.TotalMilliseconds).NoSync();
        }
        string? partition = PartitionId(job);
        if (job.State == JobState.Scheduled)
        {
            await _dispatch.Set(job.Id, new DispatchCandidate(job.Id, job.Name, job.ApplicationVersion, job.Policy.Priority.Value, job.DueAt, job.TargetNodeId, partition, job.QueueRank)).NoSync();
            if (transition && SupportsDocumentSnapshots) ObserveScheduledDocument(_dispatch.Id(job.Id));
        }
        else if (previous?.State == JobState.Scheduled) await _dispatch.Remove(job.Id).NoSync();
        if (job.State == JobState.Running)
            await _running.Set(job.Id, new RunningEntry(job.Name, job.LeaseUntil, partition)).NoSync();
        else if (previous?.State == JobState.Running) await _running.Remove(job.Id).NoSync();
        if (partition is { } partitionId)
        {
            if (job.State == JobState.Scheduled && !await _partitionTurns.ContainsKey(partitionId))
                await _partitionTurns.Set(partitionId, 0).NoSync();
            else if (Terminal(job.State) && !await _dispatch.Any("partitionId", partitionId) &&
                     !await _running.Any("partitionId", partitionId))
                await _partitionTurns.Remove(partitionId).NoSync();
        }
        if (job.ScheduleId is { } scheduleId)
        {
            if (Terminal(job.State)) await _scheduleExecutions.Remove(job.Id).NoSync();
            else await _scheduleExecutions.Set(job.Id, new(job.Id, scheduleId)).NoSync();
        }
        if (transition) await RecordTransition(job.State, now, job.Id);
    }

    private async Task<string> Insert(JobRecord job, long delay, long now)
    {
        JobRecord? previous = await _jobs.Get(job.Id);
        await Save(job with { CreatedAt = now, DueAt = job.State == JobState.Waiting ? 0 : now + delay }, now, previous);
        return job.Id;
    }

    public Task<string> Enqueue(EnqueueRequest request, CancellationToken cancellationToken = default)
    {
        JobRecord job = Create(request);
        return Mutate(cancellationToken, async now =>
        {
            if (request.IdempotencyKey is { } key)
            {
                if ((await _dedupe.GetEntry(key)) is { Value: var existing }) return existing;
                await _dedupe.Set(key, job.Id).NoSync();
            }
            return await Insert(job, (long)request.Delay.TotalMilliseconds, now);
        }, pointReadsOnly: true, jobId: job.Id, jobTables: InsertTables);
    }

    public Task<string> EnqueueForCurrentInstance(EnqueueRequest request, string applicationVersion, string instanceId,
        CancellationToken cancellationToken = default)
    {
        ValidateId(applicationVersion);
        ValidateId(instanceId);
        if (request.IdempotencyKey is not null) throw new ArgumentException("Instance submissions cannot have an idempotency key.");
        JobRecord job = Create(request) with { ApplicationVersion = applicationVersion, TargetNodeId = instanceId };
        return Mutate(cancellationToken, async now =>
        {
            var key = new VersionKey(request.Name, applicationVersion, instanceId);
            if ((await _versions.GetEntry(key)) is { Value: var existing }) return existing;
            await _versions.Set(key, job.Id).NoSync();
            return await Insert(job, (long)request.Delay.TotalMilliseconds, now);
        }, pointReadsOnly: true, jobId: job.Id, jobTables: InsertTables);
    }

    public Task ConfigureMethod(string name, MethodPolicy policy, CancellationToken cancellationToken = default)
    {
        ValidateId(name);
        policy.Validate();
        return Mutate(cancellationToken, async _ =>
        {
            if ((await _policies.GetEntry(name)) is not { Value: var previous } || (previous with { Pools = policy.Pools }) != policy ||
                !(previous.Pools ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(policy.Pools))
            {
                await _policies.Set(name, policy).NoSync();
                await _rates.Remove(name).NoSync();
            }
            return true;
        }, pointReadsOnly: true, needsTime: false);
    }

    public Task<JobLease?> Claim(string owner, TimeSpan duration, CancellationToken cancellationToken = default) =>
        ClaimCore(owner, duration, null, null, cancellationToken);

    public Task<JobLease?> ClaimForVersion(string owner, TimeSpan duration, string applicationVersion,
        CancellationToken cancellationToken = default)
    {
        ValidateId(applicationVersion);
        return ClaimCore(owner, duration, applicationVersion, null, cancellationToken);
    }

    public Task<JobLease?> ClaimForWorker(string owner, TimeSpan duration, string applicationVersion,
        IReadOnlySet<string> jobNames, CancellationToken cancellationToken = default)
    {
        ValidateId(applicationVersion);
        ArgumentNullException.ThrowIfNull(jobNames);
        return ClaimForWorker(owner, duration, applicationVersion, jobNames, "default", cancellationToken);
    }

    public Task<JobLease?> ClaimForWorker(string owner, TimeSpan duration, string applicationVersion,
        IReadOnlySet<string> jobNames, string pool, CancellationToken cancellationToken = default)
    {
        ValidateId(applicationVersion);
        ValidateId(pool);
        ArgumentNullException.ThrowIfNull(jobNames);
        return ClaimCore(owner, duration, applicationVersion, jobNames, cancellationToken, pool);
    }

    private Task<JobLease?> ClaimCore(string owner, TimeSpan duration, string? applicationVersion,
        IReadOnlySet<string>? jobNames, CancellationToken ct, string pool = "default")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        long milliseconds = Duration(duration);
        return Mutate<JobLease?>(ct, async now =>
        {
            int pending = Session.ClaimPending ?? await _dispatch.CountAll();
            if (Session.ClaimPending is null && pending != await _jobs.Count("state", JobState.Scheduled.Value))
                throw new InvalidDataException("Required dispatch metadata is missing or inconsistent.");
            if (pending == 0) return null;
            var blocked = Session.BlockedMethods ??= new HashSet<string>(StringComparer.Ordinal);
            var blockedPartitions = Session.BlockedPartitions ??= new HashSet<string>(StringComparer.Ordinal);
            await foreach (DispatchCandidate candidate in Candidates(now, applicationVersion, owner, jobNames, blocked, blockedPartitions, pending))
            {
                if (blocked.Contains(candidate.Name)) continue;
                if (candidate.PartitionId is { } partition && blockedPartitions.Contains(partition)) continue;
                bool prefetched = SupportsDocumentSnapshots && pool == _lastAdmittedPool && candidate.Name == _lastAdmittedMethod;
                if (prefetched)
                {
                    // Re-arm only after admission. Repeatedly polling a blocked method
                    // should not keep reading its payload and transition history.
                    if (!await ReadClaimDocuments(candidate.Id, now, Session.Token, candidate.Name)) return null;
                    _lastAdmittedMethod = null;
                }
                MethodPolicy? configured = await _policies.Get(candidate.Name);
                if (configured?.Pools is { Length: > 0 } pools ? Array.IndexOf(pools, pool) < 0 : pool != "default")
                {
                    blocked.Add(candidate.Name);
                    continue;
                }
                Rate usage = default;
                if (configured is not null)
                {
                    if (configured.RateLimit is not null) usage = await _rates.Get(candidate.Name);
                    if (configured.RateLimit is { } limit && usage.Until > now && usage.Count >= limit)
                    {
                        blocked.Add(candidate.Name);
                        continue;
                    }
                    var blockedByLimit = await ConcurrencyLimits(candidate, configured.MaxConcurrency, configured.MaxConcurrencyPerPartition, now);
                    if (blockedByLimit.Method) { blocked.Add(candidate.Name); continue; }
                    if (blockedByLimit.Partition) { blockedPartitions.Add(candidate.PartitionId!); continue; }
                }
                if (SupportsDocumentSnapshots)
                {
                    if (!prefetched && !await ReadClaimDocuments(candidate.Id, now, Session.Token)) return null;
                    _lastAdmittedMethod = candidate.Name;
                    _lastAdmittedPool = pool;
                }
                JobRecord job = await _jobs.Get(candidate.Id) ?? throw new InvalidDataException("Dispatch document has no job.");
                if (job.State != JobState.Scheduled || job.DueAt != candidate.DueAt || job.Name != candidate.Name ||
                    job.ApplicationVersion != candidate.ApplicationVersion || job.TargetNodeId != candidate.TargetNodeId || job.Policy.Priority.Value != candidate.Priority ||
                    PartitionId(job) != candidate.PartitionId || job.QueueRank != candidate.QueueRank)
                    throw new InvalidDataException("Dispatch document does not match its job.");
                if (configured is { RateLimit: not null })
                {
                    if (usage.Until <= now) usage = new Rate(now + (long)configured.RateWindow.TotalMilliseconds, 0);
                    await _rates.Set(job.Name, new Rate(usage.Until, usage.Count + 1)).NoSync();
                }
                JobRecord claimed = job with { State = JobState.Running, Attempt = job.Attempt + 1,
                    Version = job.Version + 1, Token = Guid.NewGuid().ToString("N"), Owner = owner, WorkerPool = pool,
                    LeaseUntil = now + milliseconds, LastLeaseUntil = now + milliseconds, LastOwner = owner,
                    LastLeaseRenewedAt = 0, LeaseLossReason = null, StartedAt = now, UpdatedAt = now, CompletedAt = 0,
                    Progress = null, ProgressMessage = null, ProgressUpdatedAt = 0 };
                _dispatch.RemoveScannedEntry(job.Id);
                await Save(claimed, now, job);
                if (candidate.PartitionId is { } claimedPartition)
                {
                    long turn = checked(await _metadata.Get("partitionTurn") + 1);
                    await _metadata.Set("partitionTurn", turn).NoSync();
                    await _partitionTurns.Set(claimedPartition, turn).NoSync();
                }
                return new JobLease(await WithPayload(claimed), claimed.Token!, claimed.Version);
            }
            return null;
        }, controlIds: _claimControlIds, emptyClaimResult: static () => null);
    }

    private async ValueTask<JobRecord?> Owned(JobLease lease, long now) =>
        (await _jobs.GetEntry(lease.Job.Id)) is { Value: var job } && job.State == JobState.Running &&
        job.Token == lease.Token && job.Version == lease.Version && job.LeaseUntil > now ? job : null;

    public Task<bool> Interrupt(JobLease lease, string error, CancellationToken cancellationToken = default) =>
        ReleaseExecution(lease, error, quarantine: false, cancellationToken);

    public Task<bool> Quarantine(JobLease lease, string error, CancellationToken cancellationToken = default) =>
        ReleaseExecution(lease, error, quarantine: true, cancellationToken);

    private Task<bool> ReleaseExecution(JobLease lease, string error, bool quarantine, CancellationToken ct) =>
        Mutate(ct, async now =>
        {
            JobRecord? job = await Owned(lease, now);
            if (job is null) return false;
            JobState state = quarantine ? JobState.DeadLettered : job.CancelRequested ? JobState.Cancelled : JobState.Scheduled;
            JobRecord released = job with
            {
                State = state, Token = null, Owner = null, LeaseUntil = 0, Version = job.Version + 1,
                Attempt = state == JobState.Scheduled ? Math.Max(0, job.Attempt - 1) : job.Attempt,
                DueAt = state == JobState.Scheduled ? now : job.DueAt,
                Error = error[..Math.Min(error.Length, 1024)]
            };
            await Save(released, now, job);
            await AdvanceChain(released, now);
            return true;
        }, lane: _completions);

    public Task<LeaseStatus> Renew(JobLease lease, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        long milliseconds = Duration(duration);
        // Return the owned record through the same reference-type transaction path
        // already used by claims. Map the committed attempt only, including retries.
        return Status(Mutate<JobRecord?>(cancellationToken, async now =>
        {
            JobRecord? job = await Owned(lease, now);
            if (job is null) return null;
            var renewed = job with { LeaseUntil = now + milliseconds, LastLeaseUntil = now + milliseconds, LastLeaseRenewedAt = now };
            if (renewed.Payload.Length != 0)
            {
                // Upgrade an in-flight format 4 lease when it first renews.
                await _payloads.Set(job.Id, renewed.Payload);
                renewed = renewed with { Payload = "" };
            }
            await _jobs.Set(job.Id, renewed);
            await _running.Set(job.Id, new RunningEntry(job.Name, renewed.LeaseUntil, PartitionId(job)));
            return renewed;
        }, publishChanges: false, lane: _renewals, pointReadsOnly: true, jobId: lease.Job.Id, jobTables: RenewalTables));

        static async Task<LeaseStatus> Status(Task<JobRecord?> transaction)
        {
            JobRecord? job = await transaction.ConfigureAwait(false);
            if (job is null) return LeaseStatus.Lost;
            return job.CancelRequested ? LeaseStatus.CancellationRequested : LeaseStatus.Renewed;
        }
    }

    public Task<bool> Finish(JobLease lease, JobOutcome outcome, string? error, TimeSpan retryDelay,
        CancellationToken cancellationToken = default)
    {
        if (!JobOutcome.IsDefined(outcome.Value) || retryDelay < TimeSpan.Zero || retryDelay > TimeSpan.FromDays(30))
            throw new ArgumentOutOfRangeException();
        return Mutate(cancellationToken, async now =>
        {
            JobRecord? job = await Owned(lease, now);
            if (job is null) return false;
            JobState state = job.CancelRequested || outcome == JobOutcome.Cancelled ? JobState.Cancelled :
                outcome == JobOutcome.Succeeded ? JobState.Succeeded :
                job.FailureCount + 1 >= job.Policy.MaxAttempts ? JobState.DeadLettered : JobState.Scheduled;
            JobRecord finished = job with { FailureCount = job.FailureCount + (outcome == JobOutcome.Failed ? 1 : 0), State = state, Token = null, Owner = null, LeaseUntil = 0,
                Version = job.Version + 1, Error = error is null ? "" : error[..Math.Min(error.Length, 1024)],
                Progress = outcome == JobOutcome.Succeeded && job.Progress is not null ? 100 : job.Progress,
                DueAt = state == JobState.Scheduled ? now + (long)retryDelay.TotalMilliseconds : job.DueAt };
            await Save(finished, now, job);
            await AdvanceChain(finished, now);
            return true;
        }, lane: _completions, controlIds: _finishControlIds, jobId: lease.Job.Id,
            jobTables: outcome == JobOutcome.Failed && lease.Job.Policy?.MaxAttempts > 1 ? FinishTables : TerminalFinishTables);
    }

    public Task<bool> Cancel(string id, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        return Mutate(cancellationToken, async now =>
        {
            if ((await _jobs.GetEntry(id)) is not { Value: var job } || Terminal(job.State)) return false;
            JobRecord cancelled = job with { CancelRequested = true };
            if (job.State != JobState.Running)
                cancelled = cancelled with { State = JobState.Cancelled, Version = job.Version + 1 };
            await Save(cancelled, now, job);
            await AdvanceChain(cancelled, now);
            return true;
        });
    }
}
