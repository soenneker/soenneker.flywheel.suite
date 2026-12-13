using Soenneker.Extensions.ValueTask;
using Soenneker.Cron.Parser;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Communication.Requests;
using Soenneker.Flywheel.Communication.Responses;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore
{
    private LibrarianTable<string, Schedule> _schedules => Session.Schedules;
    private LibrarianTable<string, string[]> _chains => Session.Chains;

    public Task<IReadOnlyList<string>> EnqueueChain(IReadOnlyList<EnqueueRequest> steps, string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        if (steps.Count is < 1 or > 100 || idempotencyKey?.Length > 256 || steps.Any(s => s.IdempotencyKey is not null))
            throw new ArgumentException("Chains require 1–100 steps without step idempotency keys.");
        EnqueueRequest[] requests = steps.ToArray();
        JobRecord[] jobs = requests.Select(Create).ToArray();
        return Mutate<IReadOnlyList<string>>(cancellationToken, async now =>
        {
            if (idempotencyKey is not null && (await _chains.GetEntry(idempotencyKey)) is { Value: var existing })
                return existing.ToArray();
            string[] ids = jobs.Select(j => j.Id).ToArray();
            string workflowId = Guid.NewGuid().ToString("N");
            await _workflows.Set(workflowId, new(workflowId, ids, []));
            for (int i = 0; i < jobs.Length; i++)
            {
                if (i + 1 < ids.Length) await _dependents.Set(ids[i], [ids[i + 1]]);
                await Insert(jobs[i] with { State = i == 0 ? JobState.Scheduled : JobState.Waiting,
                    WorkflowId = workflowId, PredecessorIds = i == 0 ? [] : [ids[i - 1]],
                    ParentJobId = i == 0 ? null : ids[i - 1], NextJobId = i + 1 == ids.Length ? null : ids[i + 1],
                    DelayAfterParent = i == 0 ? 0 : (long)requests[i].Delay.TotalMilliseconds },
                    i == 0 ? (long)requests[i].Delay.TotalMilliseconds : 0, now);
            }
            if (idempotencyKey is not null)
            {
                await _chains.Set(idempotencyKey, ids).NoSync();
                foreach (string id in ids) await _chainMembership.Set(id, idempotencyKey).NoSync();
            }
            return ids.ToArray();
        });
    }

    private async Task AdvanceChain(JobRecord parent, long now)
    {
        if (!Terminal(parent.State)) return;
        await AdvanceWorkflow(parent, now);
        string? nextId = parent.NextJobId;
        while (nextId is not null && (await _jobs.GetEntry(nextId)) is { Value: var next } && next.State == JobState.Waiting)
        {
            if (parent.State == JobState.Succeeded)
            {
                await Save(next with { State = JobState.Scheduled, DueAt = now + next.DelayAfterParent }, now, next);
                return;
            }
            var cancelled = next with { State = JobState.Cancelled, CancelRequested = true, DependencySkipped = true, Version = next.Version + 1,
                Error = "Predecessor did not succeed." };
            await Save(cancelled, now, next);
            await AdvanceWorkflow(cancelled, now);
            nextId = next.NextJobId;
        }
    }

    public Task<bool> AddRecurring(string id, EnqueueRequest request, TimeSpan interval,
        CancellationToken cancellationToken = default, bool coalesceOccurrences = false)
    {
        ValidateId(id);
        if (request.IdempotencyKey is not null || interval < TimeSpan.FromSeconds(1))
            throw new ArgumentException("Invalid recurring schedule.");
        long milliseconds = Duration(interval);
        JobRecord job = Create(request);
        return Mutate(cancellationToken, async now =>
        {
            if (!await _schedules.TryAdd(id, new Schedule(job, milliseconds, now, CoalesceOccurrences: coalesceOccurrences)).NoSync()) return false;
            return true;
        });
    }

    public Task<bool> AddCron(string id, EnqueueRequest request, string expression, string timeZoneId = "UTC",
        bool includeSeconds = false, CancellationToken cancellationToken = default, bool coalesceOccurrences = false)
    {
        ValidateId(id);
        if (request.IdempotencyKey is not null || request.Delay != TimeSpan.Zero)
            throw new ArgumentException("Invalid cron schedule.");
        CronSchedule cron = CronParser.Parse(expression, timeZoneId, includeSeconds);
        JobRecord job = Create(request);
        return Mutate(cancellationToken, async now =>
        {
            if ((await _schedules.ContainsKey(id))) return false;
            long? next = cron.Next(DateTimeOffset.FromUnixTimeMilliseconds(now))?.ToUnixTimeMilliseconds()
                ?? throw new ArgumentException("Cron expression has no future occurrence.", nameof(expression));
            await _schedules.Set(id, new Schedule(job, 0, next, expression, timeZoneId, includeSeconds, CoalesceOccurrences: coalesceOccurrences)).NoSync();
            return true;
        });
    }

    private async Task<string> Occurrence(string id, Schedule schedule, long now, long? scheduledFor = null)
    {
        while (schedule.CoalesceOccurrences && await _scheduleExecutions.FindFirst("scheduleId", id) is { } outstanding)
        {
            // The index can outlive a completed or pruned execution. Only live work may
            // suppress another occurrence; repair stale entries in this same transaction.
            if (await _jobs.GetEntry(outstanding.JobId) is { Value: var execution } &&
                execution.ScheduleId == id && !Terminal(execution.State))
            {
                await _schedules.Set(id, schedule with { CoalescedOccurrences = checked(schedule.CoalescedOccurrences + 1) }).NoSync();
                return outstanding.JobId;
            }
            await _scheduleExecutions.Remove(outstanding.JobId).NoSync();
        }
        string executionId = await Insert(schedule.Job with { Id = Guid.NewGuid().ToString(), ScheduleId = id,
            ScheduledFor = scheduledFor ?? now }, 0, now);
        await _schedules.Set(id, schedule with { LastExecutionId = executionId, LastExecutionStatus = null }).NoSync();
        return executionId;
    }

    public Task<string?> RunRecurring(string scheduleId, CancellationToken cancellationToken = default)
    {
        ValidateId(scheduleId);
        return Mutate<string?>(cancellationToken, async now =>
            (await _schedules.GetEntry(scheduleId)) is { Value: var schedule } ? await Occurrence(scheduleId, schedule, now) : null);
    }

    public Task<long> GetRecurringCount(CancellationToken cancellationToken = default) =>
        Mutate(cancellationToken, async _ => (long)await _schedules.CountAll(), lane: _readers, controlIds: ScheduleControls, needsTime: false,
            probe: SupportsDocumentSnapshots ? token => ProbeCount(_schedules.Name, null, null, null, token) : null);

    public Task<IReadOnlyList<RecurringJobView>> ListRecurring(int count = 50, CancellationToken cancellationToken = default)
    {
        ValidatePage(0, count);
        return ReadSnapshot<IReadOnlyList<RecurringJobView>>(cancellationToken, async now =>
        {
            var schedules = await _schedules.Range<RecurringScheduleSummary>("order", minimum: "", take: count);
            string[] ids = schedules.Where(pair => pair.Value.LastExecutionId is not null).Select(pair => pair.Value.LastExecutionId!).ToArray();
            RecurringJobSummary?[] executions = await _jobs.GetMany<RecurringJobSummary>(ids);
            var result = new RecurringJobView[schedules.Count];
            int executionIndex = 0;
            for (int i = 0; i < schedules.Count; i++)
            {
                var pair = schedules[i];
                RecurringScheduleSummary s = pair.Value;
                RecurringJobSummary? execution = s.LastExecutionId is null ? null : executions[executionIndex++];
                string? status = execution is null ? s.LastExecutionStatus : execution.DisplayState(now);
                result[i] = new RecurringJobView(pair.Key, s.Job.Name, s.Interval, s.DueAt, s.Cron,
                    s.TimeZoneId, s.IncludeSeconds, status, s.LastExecutionId, s.Job.IsSystem, s.Enabled, s.Revision, s.CoalesceOccurrences, s.CoalescedOccurrences);
            }
            return result;
        }, controlIds: ScheduleControls);
    }

    private const string RetiredExporter = "Flywheel.LogArchive.Export";

    protected virtual ValueTask<(bool Recovery, bool Schedules, bool Prune)?> ReadMaintenanceSnapshot(long now,
        long completedThrough, long historyThrough, long liveThrough, long nodesThrough,
        string instanceOffsetId, string retentionOffsetId, string retiredScheduleId, CancellationToken token) => new(result: null);

    private async ValueTask<(bool Complete, (long, bool, bool, bool) Result)> ProbeMaintenance(CancellationToken token)
    {
        if (await IsMaintenanceEmpty(token)) return (true, default);
        long now = await _clock(token);
        var work = await ReadMaintenanceSnapshot(now, CompletedThrough(now), HistoryThrough(now), LiveThrough(now), NodesThrough(now),
            _stringIds.Get("instanceRepairOffset"), _stringIds.Get("retentionOffset"), _stringIds.Get(RetiredExporter), token);
        return work is { } due ? (true, (now, due.Recovery, due.Schedules, due.Prune)) : default;
    }

    private long CompletedThrough(long now) => _retainCompletedJobs ? now - (long)HistoryRetention.TotalMilliseconds : long.MaxValue;
    private long HistoryThrough(long now) => now / 300000 * 300000 - (long)HistoryRetention.TotalMilliseconds - 1;
    private static long LiveThrough(long now) => now / 1000 * 1000 - 60001;
    private static long NodesThrough(long now) => now - (long)InstanceGracePeriod.TotalMilliseconds;

    protected virtual ValueTask<bool> IsMaintenanceEmpty(CancellationToken token) => new(false);

    protected virtual bool SupportsMaintenanceSnapshot => false;

    public async Task Maintain(int batchSize, CancellationToken cancellationToken = default)
    {
        if (batchSize is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(batchSize));
        // An idle host only needs a hint for these phases. Each nonempty phase checks eligibility again
        // in its own fenced transaction. Work arriving after a probe is picked up by the next pass.
        var (cutoff, recovery, schedules, prune) = await Mutate(cancellationToken, async now =>
        {
            var leases = _running.CountRange("value.leaseUntil", minimum: long.MinValue, maximum: now, validateRange: false).AsTask();
            var due = _schedules.CountRange("value.dueAt", minimum: long.MinValue, maximum: now, validateRange: false).AsTask();
            await Task.WhenAll(leases, due);
            return (now, await leases != 0, await due != 0, true);
        }, pointReadsOnly: true, lane: _readers, probe: SupportsMaintenanceSnapshot ? ProbeMaintenance : null, maintenance: true);
        if (recovery) await Drain(RecoverExpired);
        if (schedules) await Drain(ScheduleDue);
        if (prune || recovery || schedules) await Drain(PruneHistory);

        async Task Drain(Func<int, long, CancellationToken, Task<int>> process)
        {
            int size = Math.Min(batchSize, 8);
            for (int remaining = batchSize; remaining > 0;)
            {
                int take = Math.Min(remaining, size);
                try
                {
                    if (await process(take, cutoff, cancellationToken) < take) break;
                    remaining -= take;
                }
                catch (TimeoutException) when (take > 1 && !cancellationToken.IsCancellationRequested)
                {
                    size = Math.Max(1, take / 2);
                }
            }
        }
    }

    private Task<int> RecoverExpired(int batchSize, long cutoff, CancellationToken ct) =>
        Mutate(ct, async now =>
        {
            var expiredLeases = await _running.Range("value.leaseUntil", minimum: long.MinValue, maximum: cutoff, take: batchSize);
            foreach (var lease in expiredLeases)
            {
                JobRecord job = await _jobs.Get(lease.Key) ?? throw new InvalidDataException("Running metadata has no job.");
                if (job.State != JobState.Running || job.LeaseUntil != lease.Value.LeaseUntil)
                    throw new InvalidDataException("Running metadata does not match its job.");
                JobState state = job.CancelRequested ? JobState.Cancelled :
                    job.StaleRestartCount >= job.Policy.MaxStaleRestarts ? JobState.DeadLettered : JobState.Scheduled;
                long delay = (long)job.Policy.RetryDelay(job.StaleRestartCount + 1, Random.Shared.NextDouble()).TotalMilliseconds;
                JobRecord recovered = job with { StaleRestartCount = job.StaleRestartCount + (state == JobState.Scheduled ? 1 : 0), State = state, Token = null, Owner = null, LeaseUntil = 0,
                    LastOwner = job.Owner, LastLeaseUntil = job.LeaseUntil,
                    LeaseLossReason = job.LeaseLossReason ?? "The lease deadline passed without a successful renewal. The worker did not record a cause; check its host logs for shutdown, restart, or storage failures.",
                    Version = job.Version + 1, Error = "Lease expired", DueAt = state == JobState.Scheduled ? now + delay : job.DueAt };
                await Save(recovered, now, job);
                await AdvanceChain(recovered, now);
            }
            return expiredLeases.Count;
        }, maintenance: true);

    private Task<int> ScheduleDue(int batchSize, long cutoff, CancellationToken ct) =>
        Mutate(ct, async now =>
        {
            var dueSchedules = await _schedules.Range("value.dueAt", minimum: long.MinValue, maximum: cutoff, take: batchSize);
            if (dueSchedules.Count != 0)
                FlywheelStorageMetrics.ScheduleLag.Record(now - dueSchedules[0].Value.DueAt!.Value);
            foreach (var pair in dueSchedules)
            {
                Schedule s = pair.Value;
                if (pair.Key == RetiredExporter && s.Job.IsSystem) { await _schedules.Remove(pair.Key); continue; }
                long due = s.DueAt!.Value;
                long? next = s.Cron is null ? due + ((now - due) / s.Interval + 1) * s.Interval :
                    CronParser.Parse(s.Cron, s.TimeZoneId, s.IncludeSeconds)
                        .Next(DateTimeOffset.FromUnixTimeMilliseconds(now))?.ToUnixTimeMilliseconds();
                await Occurrence(pair.Key, s with { DueAt = next }, now, due);
            }
            return dueSchedules.Count;
        }, maintenance: true);

    private async Task<int> PruneHistory(int batchSize, long cutoff, CancellationToken ct)
    {
        var (processed, continuing) = await Mutate(ct, async now =>
        {
            var offsets = await _metadata.GetMany<long>(["instanceRepairOffset", "retentionOffset"]);
            int instanceRepairOffset = (int)Math.Min(int.MaxValue, offsets[0]);
            int retentionOffset = (int)Math.Min(int.MaxValue, offsets[1]);
            var checksRead = _instanceChecks.Range("value", minimum: long.MinValue, maximum: now, take: batchSize).AsTask();
            var instancesRead = _jobs.Range("value.targetNodeId", minimum: "", skip: instanceRepairOffset, take: batchSize).AsTask();
            var jobsRead = _jobs.Range("completedAt", minimum: long.MinValue,
                maximum: CompletedThrough(now), skip: retentionOffset, take: batchSize).AsTask();
            var historyRead = _history.Range("key", maximum: HistoryThrough(now), take: batchSize).AsTask();
            var logsRead = _logs.Range("value.expiresAt", minimum: long.MinValue, maximum: now, take: batchSize).AsTask();
            var retiredRead = _schedules.Get(RetiredExporter).AsTask();
            var dispatchRead = _dispatch.Range("value.name", minimum: RetiredExporter, maximum: RetiredExporter, take: batchSize).AsTask();
            var ratesRead = _rates.Range("value.until", minimum: long.MinValue, maximum: now, take: batchSize).AsTask();
            // Complete every independent read before staging lifecycle changes or releasing the lane.
            await Task.WhenAll(checksRead, instancesRead, jobsRead, historyRead, logsRead, retiredRead, dispatchRead, ratesRead,
                PruneLive(now, batchSize), PruneServers(now, batchSize));
            var instanceChecks = await checksRead;
            var instanceJobs = await instancesRead;
            var expiredJobs = (await jobsRead).Select(e => e.Value).ToList();
            var expiredHistory = await historyRead;
            var expiredLogs = await logsRead;
            // Older records can lack cleanup tracking. Repair bounded pages without postponing existing checks.
            foreach (var entry in instanceJobs)
            {
                JobRecord job = entry.Value;
                if (job.TargetNodeId is not null && !Terminal(job.State) && !await _instanceChecks.ContainsKey(job.Id))
                    await _instanceChecks.Set(job.Id, Math.Max(now, job.CreatedAt + (long)InstanceGracePeriod.TotalMilliseconds));
            }
            long nextInstanceOffset = instanceJobs.Count < batchSize ? 0 : (long)instanceRepairOffset + instanceJobs.Count;
            if (nextInstanceOffset == 0) await _metadata.Remove("instanceRepairOffset");
            else if (nextInstanceOffset != offsets[0]) await _metadata.Set("instanceRepairOffset", nextInstanceOffset);
            // Retire persisted schedules and queued executions from the removed archive exporter.
            if (await retiredRead is { Job.IsSystem: true })
                await _schedules.Remove(RetiredExporter);
            foreach (var pending in await dispatchRead)
            {
                if (await _jobs.Get(pending.Key) is { IsSystem: true } job)
                    await Save(job with { State = JobState.Cancelled, CancelRequested = true, Version = job.Version + 1,
                        Error = "Log archiving has been removed." }, now, job);
            }
            foreach (var check in instanceChecks)
            {
                JobRecord? job = await _jobs.Get(check.Key);
                if (job is null || Terminal(job.State) || job.TargetNodeId is null)
                {
                    await _instanceChecks.Remove(check.Key);
                    continue;
                }
                Node node = await _nodes.Get(job.TargetNodeId);
                if (node.ExpiresAt + (long)InstanceGracePeriod.TotalMilliseconds > now ||
                    job.State == JobState.Running && job.LeaseUntil > now)
                {
                    await _instanceChecks.Set(job.Id, now + (long)InstanceGracePeriod.TotalMilliseconds);
                    continue;
                }
                JobRecord abandoned = job with { State = JobState.DeadLettered, Token = null, Owner = null,
                    LeaseUntil = 0, Version = job.Version + 1, Error = "The target instance is no longer available." };
                await Save(abandoned, now, job);
                await AdvanceChain(abandoned, now);
            }
            int candidateCount = expiredJobs.Count;
            var continuing = new List<string>();
            if (candidateCount != 0) expiredJobs = await RetainWorkflowMembers(expiredJobs, now, continuing);
            // Move past protected workflow members so they cannot starve unrelated history cleanup.
            long nextRetentionOffset = candidateCount < batchSize ? 0 :
                (long)retentionOffset + Math.Max(0, candidateCount - expiredJobs.Count);
            if (nextRetentionOffset == 0) await _metadata.Remove("retentionOffset");
            else if (nextRetentionOffset != offsets[1]) await _metadata.Set("retentionOffset", nextRetentionOffset);
            foreach (JobRecord job in expiredJobs) await RemoveExpiredJob(job, now);
            foreach (var bucket in expiredHistory) _history.RemoveScannedEntry(bucket.Key);
            foreach (var rate in await ratesRead) _rates.RemoveScannedEntry(rate.Key);
            foreach (var log in expiredLogs)
                if (await _logs.Get(log.Key) is { } remaining) await PruneLogPages(log.Key, remaining, now);
            return (Math.Max(candidateCount, Math.Max(expiredLogs.Count, expiredHistory.Count)), continuing);
        }, maintenance: true);
        foreach (string workflowId in continuing)
        {
            int take = batchSize;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    bool more = await Mutate(ct, async now =>
                    {
                        var workflow = await _workflows.Get(workflowId);
                        if (workflow is not { Pruning: true }) return false;
                        string[] ids = workflow.JobIds.Take(take).ToArray();
                        var jobs = await _jobs.GetMany<JobRecord>(ids);
                        foreach (var job in jobs)
                        {
                            if (job is null) throw new InvalidDataException("Workflow member is missing during retention.");
                            await RemoveExpiredJob(job, now);
                            await _dependents.Remove(job.Id);
                            await _joins.Remove(job.Id);
                        }
                        return await RetireMembers(workflow, workflow.JobIds[ids.Length..]);
                    });
                    if (!more) break;
                }
                catch (TimeoutException) when (take > 1 && !ct.IsCancellationRequested) { take = Math.Max(1, take / 2); }
            }
        }
        return processed;
    }

    private async Task RemoveExpiredJob(JobRecord job, long now)
    {
        if (job.ScheduleId is { } scheduleId && (await _schedules.GetEntry(scheduleId)) is { Value: var s } && s.LastExecutionId == job.Id)
            await _schedules.Set(scheduleId, s with { LastExecutionStatus = job.DisplayState(now) }).NoSync();
        if (job.ManualJobId is { } manualId && await _manualJobs.Get(manualId) is { } manual && manual.LastExecutionId == job.Id)
            await _manualJobs.Set(manualId, manual with { LastExecutionStatus = job.DisplayState(now) }).NoSync();
        await _scheduleExecutions.Remove(job.Id).NoSync();
        await _jobs.Remove(job.Id).NoSync();
        await _payloads.Remove(job.Id);
        if (await _logs.Get(job.Id) is { } jobLogs) await PruneLogPages(job.Id, jobLogs, now);
        foreach (var marker in await _dedupe.FindEntries("value", job.Id)) await _dedupe.Remove(marker.Key).NoSync();
        if (await _chainMembership.Get(job.Id) is { } chain)
        {
            // A later retention chunk can run after this idempotency key has been reused.
            if (await _chains.Get(chain) is { } members && Array.IndexOf(members, job.Id) >= 0)
                await _chains.Remove(chain).NoSync();
            await _chainMembership.Remove(job.Id).NoSync();
        }
    }
}
