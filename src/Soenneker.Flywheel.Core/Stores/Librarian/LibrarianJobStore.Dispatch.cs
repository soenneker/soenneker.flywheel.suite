namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore
{
    private static string? PartitionId(Communication.Dtos.JobRecord job) => job.Policy.PartitionKey is { } key
        ? $"{job.Name.Length}:{job.Name}{key}" : null;

    private async ValueTask ReadClaimDocuments(string jobId, long now, CancellationToken ct)
    {
        string id = _stringIds.Get(jobId);
        int shard = Shard(jobId);
        string history = _history.Id(now / 300000 * 300000 + shard);
        string live = _live.Id(now / 1000 * 1000 + shard);
        string feed = FeedKeys[shard];
        string?[] rows = await ReadDocuments([_jobs.Name, _dispatch.Name, _running.Name, _payloads.Name, _history.Name, _live.Name, Control],
            [id, id, id, id, history, live, feed], ct);
        _jobs.SeedRead(id, rows[0]);
        _dispatch.SeedRead(id, rows[1]);
        _running.SeedRead(id, rows[2]);
        _payloads.SeedRead(id, rows[3]);
        _history.SeedRead(history, rows[4]);
        _live.SeedRead(live, rows[5]);
        Session.FeedKey = feed;
        Session.FeedValue = rows[6];
    }

    protected virtual ValueTask<(bool Method, bool Partition)?> ReadConcurrencyLimits(string method, int? methodLimit,
        string? partition, int? partitionLimit, long now, CancellationToken token) => new(result: null);

    private async ValueTask<(bool Method, bool Partition)> ConcurrencyLimits(DispatchCandidate candidate, int? methodMax, int? partitionMax, long now)
    {
        if (candidate.PartitionId is null) partitionMax = null;
        if (methodMax is null && partitionMax is null) return default;
        if (await ReadConcurrencyLimits(candidate.Name, methodMax, candidate.PartitionId, partitionMax, now, Session.Token) is { } observed)
        {
            _running.TrackScan();
            return observed;
        }
        bool method = methodMax is int max && await RunningCount(candidate.Name, now) >= max;
        return (method, !method && partitionMax is int cap && await PartitionRunningCount(candidate.PartitionId!, now) >= cap);
    }

    private async Task<int> RunningCount(string name, long now) => UseServerQueries
        ? await _running.Count(entry => entry.Value.Name == name && entry.Value.LeaseUntil > now)
        : await CountActiveEntries("value.name", name, now);

    private async Task<int> PartitionRunningCount(string partitionId, long now) => UseServerQueries
        ? await _running.Count(entry => entry.Value.PartitionId == partitionId && entry.Value.LeaseUntil > now)
        : await CountActiveEntries("value.partitionId", partitionId, now);

    private async Task<int> CountActiveEntries(string field, string value, long now)
    {
        var entries = await _running.FindEntries(field, value);
        int count = 0;
        for (int i = 0; i < entries.Count; i++)
            if (entries[i].Value.LeaseUntil > now) count++;
        return count;
    }

    private async IAsyncEnumerable<DispatchCandidate> Candidates(long now, string? version, string owner,
        IReadOnlySet<string>? jobNames, HashSet<string> blocked, HashSet<string> blockedPartitions, int pending)
    {
        // Fall back whenever any queued document uses the older ordering layout,
        // so a rolling upgrade cannot hide work or change priority ordering.
        bool ordered = Session.ClaimOrdered ?? (await _dispatch.CountRange("value.orderVersion", minimum: 2, maximum: 2) == pending &&
            await _dispatch.CountRange("value.order", minimum: "") == pending);
        if (!ordered)
        {
            var entries = await _dispatch.Range("value.dueAt", maximum: now);
            DispatchCandidate[] eligible = entries.Select(entry => entry.Value)
                .Where(candidate => candidate.ApplicationVersion is null || candidate.ApplicationVersion == version)
                .Where(candidate => candidate.TargetNodeId is null || candidate.TargetNodeId == owner)
                .Where(candidate => jobNames is null || jobNames.Contains(candidate.Name))
                .OrderBy(candidate => candidate.QueueRank).ThenByDescending(candidate => candidate.Priority).ThenBy(candidate => candidate.DueAt)
                .ThenBy(candidate => candidate.Id, StringComparer.Ordinal).ToArray();
            var turns = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (string id in eligible.Where(candidate => candidate.PartitionId is not null).Select(candidate => candidate.PartitionId!).Distinct())
                turns[id] = await _partitionTurns.Get(id);
            // Keep method/priority positions and unkeyed ordering intact. Within each keyed method and
            // priority, the least recently served partition goes first, then its oldest due job.
            var fair = eligible.Where(candidate => candidate.PartitionId is not null)
                .GroupBy(candidate => (candidate.Name, candidate.Priority, candidate.QueueRank))
                .ToDictionary(group => group.Key, group => new Queue<DispatchCandidate>(group.OrderBy(candidate => turns[candidate.PartitionId!])));
            foreach (DispatchCandidate candidate in eligible)
                yield return candidate.PartitionId is null ? candidate : fair[(candidate.Name, candidate.Priority, candidate.QueueRank)].Dequeue();
            yield break;
        }

        // The ordered index often answers a claim in its first page, including with older
        // Librarian packages. A keyed head still needs its method's partition fairness check.
        if (UseServerQueries)
        {
            IReadOnlyList<LibrarianEntry<string, DispatchCandidate>> head;
            if (Session.ClaimHead is { } documents)
            {
                var entries = new LibrarianEntry<string, DispatchCandidate>[documents.Length];
                for (int i = 0; i < entries.Length; i++)
                    entries[i] = LibrarianTable<string, DispatchCandidate>.Decode(documents[i]);
                head = entries;
            }
            else head = await _dispatch.Range("value.order", minimum: "", take: 16);
            bool needsPartitionCheck = false;
            foreach (var entry in head)
            {
                var candidate = entry.Value;
                if (candidate.DueAt > now || candidate.ApplicationVersion is not null && candidate.ApplicationVersion != version ||
                    candidate.TargetNodeId is not null && candidate.TargetNodeId != owner || jobNames is not null && !jobNames.Contains(candidate.Name) ||
                    blocked.Contains(candidate.Name)) continue;
                if (candidate.PartitionId is not null)
                {
                    needsPartitionCheck = true;
                    break;
                }
                yield return candidate;
            }
            if (head.Count == 0 || (!needsPartitionCheck && head.Count == pending)) yield break;
        }

        if (!UseServerQueries)
        {
            while (true)
            {
                DispatchCandidate? first = null, selected = null;
                long bestTurn = long.MaxValue;
                HashSet<string>? partitions = null;
                int offset = 0;
                bool groupComplete = false;
                while (!groupComplete)
                {
                    var page = await _dispatch.Range("value.order", minimum: "", skip: offset, take: 64);
                    foreach (var entry in page)
                    {
                        DispatchCandidate candidate = entry.Value;
                        if (first is not null && (candidate.Priority != first.Priority || candidate.QueueRank != first.QueueRank))
                        {
                            groupComplete = true;
                            break;
                        }
                        if (candidate.DueAt > now || candidate.ApplicationVersion is not null && candidate.ApplicationVersion != version ||
                            candidate.TargetNodeId is not null && candidate.TargetNodeId != owner || jobNames is not null && !jobNames.Contains(candidate.Name) ||
                            blocked.Contains(candidate.Name) || candidate.PartitionId is { } p && blockedPartitions.Contains(p)) continue;
                        first ??= candidate;
                        if (first.PartitionId is null) { selected = first; groupComplete = true; break; }
                        if (candidate.Name != first.Name || candidate.PartitionId is not { } partition) continue;
                        partitions ??= new HashSet<string>(StringComparer.Ordinal);
                        if (!partitions.Add(partition)) continue;
                        long turn = await _partitionTurns.Get(partition);
                        if (turn < bestTurn) { selected = candidate; bestTurn = turn; }
                        if (turn == 0) { groupComplete = true; break; }
                    }
                    if (page.Count < 64) break;
                    offset += page.Count;
                }
                if (selected is null) yield break;
                yield return selected;
            }
        }

        // The compound ordering field allows a bounded server page instead of loading the entire backlog.
        string[]? names = jobNames?.ToArray();
        while (true)
        {
            // Null fields are omitted by the storage serializer. Negating the string-presence range includes
            // both missing and explicit-null values; scalar equality to null only matches explicit nulls.
            var query = (await _dispatch.Query()).Where(entry => entry.Value.DueAt <= now &&
                (!entry.Value.ApplicationVersion!.StartsWith("", StringComparison.Ordinal) || entry.Value.ApplicationVersion == version) &&
                (!entry.Value.TargetNodeId!.StartsWith("", StringComparison.Ordinal) || entry.Value.TargetNodeId == owner));
            if (names is not null) query = query.Where(entry => names.Contains(entry.Value.Name));
            if (blocked.Count != 0)
            {
                string[] excluded = blocked.ToArray();
                query = query.Where(entry => !excluded.Contains(entry.Value.Name));
            }
            if (blockedPartitions.Count != 0)
            {
                string[] excludedPartitions = blockedPartitions.ToArray();
                query = query.Where(entry => !entry.Value.PartitionId!.StartsWith("", StringComparison.Ordinal) ||
                    !excludedPartitions.Contains(entry.Value.PartitionId));
            }
            var first = await _dispatch.First(query.OrderBy(entry => entry.Value.Order));
            if (first is null) yield break;
            DispatchCandidate selected = first.Value;
            if (selected.PartitionId is { } selectedPartition)
            {
                long selectedTurn = await _partitionTurns.Get(selectedPartition);
                if (selectedTurn == 0) { yield return selected; continue; }
                string prefix = $"{selected.Name.Length}:{selected.Name}";
                // One fairness record per active partition; fetch at most one eligible job per partition,
                // never all jobs in a tenant's backlog. Priority and method ordering remain authoritative.
                var visited = new HashSet<string>(blockedPartitions, StringComparer.Ordinal) { selectedPartition };
                while (true)
                {
                    string[] excluded = visited.ToArray();
                    var partition = await _partitionTurns.First((await _partitionTurns.Query())
                        .Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal) && entry.Value <= selectedTurn && !excluded.Contains(entry.Key))
                        .OrderBy(entry => entry.Value));
                    if (partition is null) break;
                    visited.Add(partition.Key);
                    string key = partition.Key;
                    string name = selected.Name;
                    int priority = selected.Priority;
                    long rank = selected.QueueRank;
                    var head = await _dispatch.First(query.Where(entry => entry.Value.Name == name &&
                        entry.Value.QueueRank == rank && entry.Value.Priority == priority && entry.Value.PartitionId == key).OrderBy(entry => entry.Value.Order));
                    if (head is null) continue;
                    if (partition.Value < selectedTurn || StringComparer.Ordinal.Compare(head.Value.Order, selected.Order) < 0)
                    {
                        selected = head.Value;
                        selectedTurn = partition.Value;
                    }
                }
            }
            yield return selected;
        }
    }
}
