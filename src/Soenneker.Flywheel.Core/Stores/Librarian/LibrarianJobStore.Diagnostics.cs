using Soenneker.Extensions.ValueTask;
using Soenneker.Librarian.Abstractions.Queries;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Communication.Logging.Dtos;
using Soenneker.Flywheel.Communication.Responses;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore
{
    private LibrarianTable<string, LogBuffer> _logs => Session.Logs;
    private LibrarianTable<string, JobLogEntry[]> _logPages => Session.LogPages;
    private LibrarianTable<string, Node> _nodes => Session.Nodes;
    private LibrarianTable<string, long> _metadata => Session.Metadata;

    public Task<bool> AppendLogs(JobLease lease, IReadOnlyList<JobLogMessage> messages, CancellationToken cancellationToken = default)
    {
        if (messages.Count is < 1 or > 50 || messages.Any(m => m.Message.Length > 4096 || m.Category.Length > 200 || m.Level.Length > 20))
            throw new ArgumentOutOfRangeException(nameof(messages));
        return Mutate(cancellationToken, async now =>
        {
            JobRecord? job = await Owned(lease, now);
            if (job is null) return false;
            if ((await _logs.GetEntry(job.Id)) is not { Value: var buffer })
                buffer = new LogBuffer();
            // Existing pages used the global sequence. The active tail always contains the latest entry.
            if (buffer.Sequence == 0 && buffer.Entries.Count > 0 && TryLogSequence(buffer.Entries[^1].Id, out long previous))
                buffer.Sequence = previous;
            foreach (JobLogMessage message in messages)
                buffer.Entries.Add(new JobLogEntry($"{now}-{++buffer.Sequence}", now, job.Attempt, message.Level, message.Category, message.Message));
            while (buffer.Entries.Count >= 50)
            {
                var page = new JobLogEntry[50];
                buffer.Entries.CopyTo(0, page, 0, page.Length);
                await _logPages.Set($"{job.Id}:{buffer.PageCount++}", page);
                buffer.Entries.RemoveRange(0, 50);
            }
            buffer.ExpiresAt = now + (long)HistoryRetention.TotalMilliseconds;
            await _logs.Set(job.Id, buffer).NoSync();
            return true;
        }, pointReadsOnly: true, jobId: lease.Job.Id, jobTables: AppendLogTables);
    }

    public Task<IReadOnlyList<JobLogEntry>> GetLogs(string jobId, int count = 200, CancellationToken cancellationToken = default, string? beforeId = null)
    {
        ValidateId(jobId);
        ValidatePage(0, count);
        if (beforeId is not null) ValidateId(beforeId);
        return ReadSnapshot<IReadOnlyList<JobLogEntry>>(cancellationToken, async now =>
        {
            if ((await _logs.GetEntry(jobId)) is not { Value: var buffer } || buffer.ExpiresAt <= now) return [];
            IReadOnlyList<JobLogEntry> entries = buffer.Entries;
            int page = buffer.PageCount;
            int end = beforeId is null ? entries.Count : buffer.Entries.FindIndex(entry => entry.Id == beforeId);
            if (end < 0)
            {
                if (!TryLogSequence(beforeId!, out long sequence)) return [];
                int low = buffer.DeletedPageCount, high = buffer.PageCount - 1;
                while (low <= high)
                {
                    int middle = low + (high - low) / 2;
                    var candidate = await _logPages.Get($"{jobId}:{middle}") ?? [];
                    if (candidate.Length == 0) return [];
                    if (!TryLogSequence(candidate[^1].Id, out long last)) return [];
                    if (last < sequence) low = middle + 1;
                    else high = middle - 1;
                }
                if (low >= buffer.PageCount) return [];
                page = low;
                JobLogEntry[] archived = await _logPages.Get($"{jobId}:{page}") ?? [];
                entries = archived;
                end = Array.FindIndex(archived, entry => entry.Id == beforeId);
                if (end < 0) return [];
            }
            var result = new List<JobLogEntry>(count);
            while (true)
            {
                int start = Math.Max(0, end - (count - result.Count));
                for (int i = end - 1; i >= start; i--)
                    result.Add(entries[i]);
                if (result.Count == count || page <= buffer.DeletedPageCount) break;
                entries = await _logPages.Get($"{jobId}:{--page}") ?? [];
                end = entries.Count;
            }
            result.Reverse();
            return result;
        }, pointReadsOnly: true);
    }

    private static bool TryLogSequence(string id, out long sequence) =>
        long.TryParse(id.AsSpan(id.LastIndexOf('-') + 1), out sequence);

    private async Task PruneLogPages(string jobId, LogBuffer buffer, long now)
    {
        int end = Math.Min(buffer.PageCount, buffer.DeletedPageCount + 10);
        while (buffer.DeletedPageCount < end)
            await _logPages.Remove($"{jobId}:{buffer.DeletedPageCount++}");
        if (buffer.DeletedPageCount == buffer.PageCount) await _logs.Remove(jobId);
        else
        {
            buffer.ExpiresAt = Math.Min(buffer.ExpiresAt, now);
            await _logs.Set(jobId, buffer);
        }
    }

    public Task<bool> SetProgress(JobLease lease, double percentage, string? message, CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(percentage) || percentage is < 0 or > 100 || message?.Length > 500)
            throw new ArgumentOutOfRangeException();
        return Mutate(cancellationToken, async now =>
        {
            JobRecord? job = await Owned(lease, now);
            if (job is null) return false;
            var updated = job with { Progress = percentage, ProgressMessage = message, ProgressUpdatedAt = now, UpdatedAt = now };
            // Save also migrates the inline payload of a legacy running job.
            if (job.Payload.Length != 0) await Save(updated, now, job);
            else await _jobs.Set(job.Id, updated);
            return true;
        }, pointReadsOnly: true, jobId: lease.Job.Id, jobTables: JobTable);
    }

    private async Task PruneServers(long now, int take)
    {
        long cutoff = NodesThrough(now);
        var candidates = await _nodes.Range("value.expiresAt", minimum: long.MinValue, maximum: cutoff, take: take, validateRange: false);
        foreach (var candidate in candidates)
        {
            // Recheck the individual node. A returning peer can refresh its TTL after the index read.
            if (await _nodes.GetEntry(candidate.Key) is { Value.ExpiresAt: var expires } && expires <= cutoff)
                Session.NotifyServers |= await _nodes.Remove(candidate.Key);
        }
    }

    public Task Heartbeat(string node, int workers, TimeSpan ttl, CancellationToken cancellationToken = default) =>
        Heartbeat(node, [new WorkerPoolCapacity("default", workers)], ttl, cancellationToken);

    public Task Heartbeat(string node, IReadOnlyList<WorkerPoolCapacity> pools, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        ValidateId(node);
        ArgumentNullException.ThrowIfNull(pools);
        if (pools.Count is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(pools));
        WorkerPoolCapacity[] capacities = pools.ToArray();
        Array.Sort(capacities, static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        int workers = 0;
        for (int i = 0; i < capacities.Length; i++)
        {
            var pool = capacities[i];
            if (string.IsNullOrWhiteSpace(pool.Name) || pool.Name.Length > 200 || pool.Workers is < 0 or > 256 ||
                i > 0 && pool.Name == capacities[i - 1].Name)
                throw new ArgumentOutOfRangeException(nameof(pools));
            workers += pool.Workers;
        }
        if (workers > 256) throw new ArgumentOutOfRangeException(nameof(pools));
        long milliseconds = Duration(ttl);
        return Mutate(cancellationToken, async now =>
        {
            Node previous = await _nodes.Get(node);
            Session.NotifyServers = previous.ExpiresAt <= now || previous.Workers != workers || !(previous.Pools ?? []).SequenceEqual(capacities);
            ServerWorkerHistoryPoint[] history = await SampleWorkerHistory(node, now, now + milliseconds, previous.WorkerHistory ?? [], cancellationToken);
            if (previous.ExpiresAt > 0) FlywheelStorageMetrics.HeartbeatAge.Record(Math.Max(0, now - previous.ExpiresAt + milliseconds));
            await _nodes.Set(node, new Node(now + milliseconds, workers) { WorkerHistory = history, Pools = capacities }).NoSync();
            return true;
        }, lane: _heartbeats, controlIds: ServerControls, jobId: node, jobTables: NodeTable);
    }

    protected virtual ValueTask<(bool Prune, int? Busy)> ReadHeartbeatSample(string node, long now, long nodesThrough,
        CancellationToken token) => new((true, null));

    private async ValueTask<ServerWorkerHistoryPoint[]> SampleWorkerHistory(string node, long now, long expiresAt,
        ServerWorkerHistoryPoint[] history, CancellationToken cancellationToken)
    {
        (bool Prune, int? Busy) sample;
        try { sample = await ReadHeartbeatSample(node, now, NodesThrough(now), Session.Token); }
        catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
        {
            FlywheelStorageMetrics.MissedWorkerSamples.Add(1);
            return history;
        }
        if (sample.Prune) await PruneServers(now, 8);
        int busy;
        try
        {
            busy = sample.Busy ?? (UseServerQueries
                ? await _jobs.ObserveCount(entry => entry.Value.Owner == node && entry.Value.LeaseUntil > now)
                : (await _jobs.Find("owner", node)).Count(j => j.State == JobState.Running && j.LeaseUntil > now));
        }
        catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
        {
            // A timed-out utilization sample must still allow the node to renew its expiry.
            FlywheelStorageMetrics.MissedWorkerSamples.Add(1);
            return history;
        }

        long bucket = now / 5000 * 5000;
        // Buckets are appended chronologically. Replace the current bucket and keep
        // one observation before the five-minute window for its left edge.
        int end = history.Length;
        while (end > 0 && history[end - 1].Timestamp >= bucket) end--;
        int start = 0;
        while (start + 1 < end && history[start + 1].Timestamp < bucket - 300000) start++;
        var result = new ServerWorkerHistoryPoint[end - start + 1];
        history.AsSpan(start, end - start).CopyTo(result);
        result[^1] = new ServerWorkerHistoryPoint(bucket, busy, expiresAt);
        return result;
    }

    private async Task<WorkerServerView> Server(string node, Node data, long now, bool includeHistory = false) =>
        ServerView(node, data, now, await WithPayloads((await _jobs.Find("owner", node)).Where(j =>
            j.State == JobState.Running && j.LeaseUntil > now).OrderBy(j => j.LeaseUntil).ToArray(), _payloads), includeHistory);

    private static WorkerServerView ServerView(string node, Node data, long now, JobRecord[] jobs, bool includeHistory) =>
        new(node, data.ExpiresAt, data.Workers, jobs)
        { Pools = data.Pools ?? [new WorkerPoolCapacity("default", data.Workers)], WorkerHistory = includeHistory ? data.WorkerHistory ?? [] : [], ObservedAt = now };

    public Task<IReadOnlyList<WorkerServerView>> ListServers(int count = 200, CancellationToken cancellationToken = default)
    {
        ValidatePage(0, count);
        return ReadSnapshot<IReadOnlyList<WorkerServerView>>(cancellationToken, async now =>
        {
            var nodes = (await _nodes.Range("value.expiresAt", minimum: now + 1))
                .OrderBy(p => p.Value.ExpiresAt).ThenBy(p => p.Key, StringComparer.Ordinal).Take(count).ToArray();
            var result = new List<WorkerServerView>(nodes.Length);
            if (UseServerQueries && nodes.Length > 1)
            {
                string[] owners = nodes.Select(entry => entry.Key).ToArray();
                var jobs = await (await _jobs.Query()).Where(entry => owners.Contains(entry.Value.Owner!)).ToList(Session.Token);
                var active = jobs.Select(entry => entry.Value).Where(job => job.State == JobState.Running && job.LeaseUntil > now);
                var byOwner = (await WithPayloads(active.ToArray(), _payloads)).ToLookup(job => job.Owner, StringComparer.Ordinal);
                foreach (var entry in nodes)
                    result.Add(ServerView(entry.Key, entry.Value, now, byOwner[entry.Key].OrderBy(job => job.LeaseUntil).ToArray(), false));
            }
            else
            {
                foreach (var entry in nodes) result.Add(await Server(entry.Key, entry.Value, now));
            }
            return result;
        }, controlIds: ServerControls);
    }

    public Task<WorkerServerView?> GetServer(string node, CancellationToken cancellationToken = default)
    {
        ValidateId(node);
        return ReadSnapshot<WorkerServerView?>(cancellationToken, async now =>
            (await _nodes.GetEntry(node)) is { Value: var data } && data.ExpiresAt > now ? await Server(node, data, now, includeHistory: true) : null, controlIds: JobsControls);
    }

    public Task<int> GetServerCount(CancellationToken cancellationToken = default) =>
        Mutate(cancellationToken, async now => await _nodes.CountRange("value.expiresAt", minimum: now + 1), lane: _readers,
            probe: SupportsDocumentSnapshots ? ProbeServerCount : null);

    private async ValueTask<(bool Complete, int Result)> ProbeServerCount(CancellationToken token)
    {
        long now = await _clock(token);
        var count = await ProbeCount(_nodes.Name, "value.expiresAt", now + 1, null, token);
        return (count.Complete, checked((int)count.Result));
    }

    public async Task<int> GetTotalWorkerCount(CancellationToken cancellationToken = default) =>
        (await GetServerCapacity(cancellationToken)).Workers;

    public Task<(int Servers, int Workers)> GetServerCapacity(CancellationToken cancellationToken = default) =>
        ReadSnapshot(cancellationToken, async now =>
        {
            var nodes = await _nodes.Range("value.expiresAt", minimum: now + 1);
            return (nodes.Count, nodes.Sum(n => n.Value.Workers));
        }, controlIds: NodesControls);

    private Task<long> StateCount(JobState state, CancellationToken ct, [System.Runtime.CompilerServices.CallerMemberName] string operation = "") =>
        Mutate(ct, async _ => (long)await _jobs.Count("state", state.Value), lane: _readers, operation: operation, controlIds: JobsControls, needsTime: false,
            probe: SupportsDocumentSnapshots ? token => ProbeCount(_jobs.Name, "value.state", state.Value, state.Value, token) : null);

    public Task<long> GetSucceededCount(CancellationToken cancellationToken = default) =>
        StateCount(JobState.Succeeded, cancellationToken);

    public Task<long> GetFailedCount(CancellationToken cancellationToken = default) =>
        StateCount(JobState.DeadLettered, cancellationToken);

    public Task<long> GetRunningCount(CancellationToken cancellationToken = default) =>
        StateCount(JobState.Running, cancellationToken);
}
