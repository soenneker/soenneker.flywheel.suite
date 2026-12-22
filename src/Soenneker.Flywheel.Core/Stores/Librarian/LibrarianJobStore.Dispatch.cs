namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore
{
    private static string? PartitionId(Communication.Dtos.JobRecord job) => job.Policy.PartitionKey is { } key
        ? $"{job.Name.Length}:{job.Name}{key}" : null;

    private string? _lastAdmittedMethod;
    private string? _lastAdmittedPool;

    // A null result means the queue changed since the ordered snapshot.
    protected virtual async ValueTask<string?[]?> ReadGuardedClaimDocuments(string[] containers, string[] ids,
        string? dispatchRevision, CancellationToken token) => await ReadDocuments(containers, ids, token);

    private async ValueTask<bool> ReadClaimDocuments(string jobId, long now, CancellationToken ct, string? method = null)
    {
        string id = _stringIds.Get(jobId);
        int shard = Shard(jobId);
        string feed = FeedKeys[shard];
        string? policyId = method is null ? null : _stringIds.Get(method);
        string?[] rows;
        if (UsesAtomicCounters && Session.ClaimDocuments is { } prefetched &&
            string.Equals(prefetched.Id, id, StringComparison.OrdinalIgnoreCase) && prefetched.Feed == feed && prefetched.Policy == policyId)
        {
            rows = prefetched.Rows;
        }
        else if (UsesAtomicCounters)
        {
            var snapshot = await ReadGuardedClaimDocuments(policyId is null ? [_jobs.Name, _running.Name, _payloads.Name, Control]
                    : [_jobs.Name, _running.Name, _payloads.Name, Control, _policies.Name],
                policyId is null ? [id, id, id, feed] : [id, id, id, feed, policyId], Session.DispatchRevision, ct);
            if (snapshot is null)
            {
                FlywheelStorageMetrics.StaleClaims.Add(1);
                Session.RetryClaim = true;
                return false;
            }
            rows = snapshot;
        }
        else
        {
            string history = _history.Id(now / 300000 * 300000 + shard);
            string live = _live.Id(now / 1000 * 1000 + shard);
            rows = await ReadDocuments(policyId is null ? [_jobs.Name, _running.Name, _payloads.Name, _history.Name, _live.Name, Control]
                    : [_jobs.Name, _running.Name, _payloads.Name, _history.Name, _live.Name, Control, _policies.Name],
                policyId is null ? [id, id, id, history, live, feed] : [id, id, id, history, live, feed, policyId], ct);
            _history.SeedRead(history, rows[3]);
            _live.SeedRead(live, rows[4]);
        }
        _jobs.SeedRead(id, rows[0]);
        _running.SeedRead(id, rows[1]);
        _payloads.SeedRead(id, rows[2]);
        Session.FeedKey = feed;
        Session.FeedValue = rows[policyId is null ? ^1 : ^2];
        if (policyId is not null) _policies.SeedRead(policyId, rows[^1]);
        return true;
    }

    protected virtual ValueTask<(bool Method, bool Partition)?> ReadConcurrencyLimits(string method, int? methodLimit,
        string? partition, int? partitionLimit, long now, CancellationToken token) => new(result: null);

    protected virtual bool SupportsIndexedRowGuards => false;

    protected virtual void ObserveClaimHeadDepth(int depth) { }
    protected virtual void ObserveScheduledDocument(string documentId) { }

    protected string? LastClaimMethod => _lastAdmittedMethod;
    protected string? LastClaimPolicyId => _lastAdmittedMethod is { } method ? _stringIds.Get(method) : null;

    // Only the claim attempt that read the ordered head can consume these rows.
    protected void SeedClaimDocuments(string id, string feed, string policyId, string?[] rows) =>
        Session.ClaimDocuments = (id, feed, policyId, rows);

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

    private static bool EqualPartitionTurns(Dictionary<string, long> turns)
    {
        if (turns.Count <= 1) return true;

        var values = turns.GetEnumerator();
        values.MoveNext();
        long first = values.Current.Value;
        while (values.MoveNext())
            if (values.Current.Value != first) return false;
        return true;
    }

    private async IAsyncEnumerable<DispatchCandidate> Candidates(long now, string? version, string owner,
        IReadOnlySet<string>? jobNames, HashSet<string> blocked, HashSet<string> blockedPartitions, int pending)
    {
        // Fall back whenever any queued document uses the older ordering layout,
        // so a rolling upgrade cannot hide work or change priority ordering.
        bool ordered = Session.ClaimOrdered ?? (await _dispatch.CountRange("value.order", minimum: DispatchCandidate.RankedOrderMinimum,
            maximum: DispatchCandidate.RankedOrderMaximum) == pending);
        if (!ordered)
        {
            var entries = await _dispatch.Range("value.dueAt", maximum: now);
            var eligible = new List<DispatchCandidate>();
            for (int i = 0; i < entries.Count; i++)
            {
                DispatchCandidate candidate = entries[i].Value;
                if ((candidate.ApplicationVersion is null || candidate.ApplicationVersion == version) &&
                    (candidate.TargetNodeId is null || candidate.TargetNodeId == owner) &&
                    (jobNames is null || jobNames.Contains(candidate.Name)))
                    eligible.Add(candidate);
            }

            // Job IDs are unique and provide the final tie-breaker for the legacy index.
            eligible.Sort(static (a, b) =>
            {
                int order = a.QueueRank.CompareTo(b.QueueRank);
                if (order == 0) order = b.Priority.CompareTo(a.Priority);
                if (order == 0) order = a.DueAt.CompareTo(b.DueAt);
                return order != 0 ? order : string.CompareOrdinal(a.Id, b.Id);
            });
            Dictionary<string, long>? turns = null;
            foreach (DispatchCandidate candidate in eligible)
            {
                if (candidate.PartitionId is not { } id) continue;
                turns ??= new(StringComparer.Ordinal);
                if (turns.TryAdd(id, 0)) turns[id] = await _partitionTurns.Get(id);
            }
            // Stable ordering by a shared turn preserves the existing queue order.
            if (turns is null || EqualPartitionTurns(turns))
            {
                foreach (DispatchCandidate candidate in eligible) yield return candidate;
                yield break;
            }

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
            string[]? documents = Session.ClaimHead;
            var head = documents is null ? await _dispatch.Range("value.order", minimum: "", take: 16) : null;
            int headCount = documents?.Length ?? head!.Count;
            bool needsPartitionCheck = false;
            for (int i = 0; i < headCount; i++)
            {
                var entry = documents is null ? head![i] : LibrarianTable<string, DispatchCandidate>.Decode(documents[i]);
                var candidate = entry.Value;
                if (candidate.DueAt > now || candidate.ApplicationVersion is not null && candidate.ApplicationVersion != version ||
                    candidate.TargetNodeId is not null && candidate.TargetNodeId != owner || jobNames is not null && !jobNames.Contains(candidate.Name) ||
                    blocked.Contains(candidate.Name)) continue;
                if (candidate.PartitionId is not null)
                {
                    needsPartitionCheck = true;
                    break;
                }
                if (documents is not null)
                {
                    ObserveClaimHeadDepth(i + 1);
                    if (SupportsIndexedRowGuards) _dispatch.SeedRead(_dispatch.Id(entry.Key), documents[i]);
                }
                yield return candidate;
            }
            if (headCount == 0 || (!needsPartitionCheck && headCount == pending)) yield break;
            if (documents is not null) ObserveClaimHeadDepth(16);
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
                    // Most claims admit the head. Read more only for filtering or partition fairness.
                    int take = offset == 0 ? 1 : 64;
                    var page = await _dispatch.Range("value.order", minimum: "", skip: offset, take: take);
                    // A future head can precede due work at a lower priority or rank.
                    // Check the due-time index before walking an entirely delayed backlog.
                    if (offset == 0 && pending > 1 && page.Count != 0 && page[0].Value.DueAt > now &&
                        await _dispatch.CountRange("value.dueAt", maximum: now) == 0) yield break;
                    for (int i = 0; i < page.Count; i++)
                    {
                        DispatchCandidate candidate = page[i].Value;
                        if (first is not null && (candidate.Priority != first.Priority || candidate.QueueRank != first.QueueRank))
                        {
                            groupComplete = true;
                            break;
                        }
                        if (candidate.DueAt > now || candidate.ApplicationVersion is not null && candidate.ApplicationVersion != version ||
                            candidate.TargetNodeId is not null && candidate.TargetNodeId != owner || jobNames is not null && !jobNames.Contains(candidate.Name) ||
                            blocked.Contains(candidate.Name) || candidate.PartitionId is { } p && blockedPartitions.Contains(p)) continue;
                        if (first is null && candidate.PartitionId is null)
                        {
                            // On rejection the caller blocks this method. Resume at the next row.
                            yield return candidate;
                            continue;
                        }
                        first ??= candidate;
                        if (candidate.Name != first.Name || candidate.PartitionId is not { } partition) continue;
                        partitions ??= new HashSet<string>(StringComparer.Ordinal);
                        if (!partitions.Add(partition)) continue;
                        long turn = await _partitionTurns.Get(partition);
                        if (turn < bestTurn) { selected = candidate; bestTurn = turn; }
                        if (turn == 0) { groupComplete = true; break; }
                    }
                    if (page.Count < take || offset + page.Count >= pending) break;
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
