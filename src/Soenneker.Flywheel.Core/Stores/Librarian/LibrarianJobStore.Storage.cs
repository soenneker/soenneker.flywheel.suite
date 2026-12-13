using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using System.Runtime.CompilerServices;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Abstractions.Transactions;
using Soenneker.Utils.Json;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore
{
    private readonly ILibrarianDatabase _database;
    private readonly LibrarianStringIds _stringIds = new();
    private readonly string[] _controlIds;
    private readonly string[] _claimControlIds;
    private readonly string[] _finishControlIds;
    private readonly string[] _sampleControlIds;
    private readonly Func<CancellationToken, ValueTask<long>> _clock;
    private readonly bool _ownsDatabase;
    private readonly TimeSpan _operationTimeout;
    private volatile bool _disposed;
    private readonly SharedJobChangeFeed _changeFeed;
    private static readonly string[] FeedKeys = Enumerable.Range(0, 16).Select(i => $"feed-{i}").ToArray();
    private static readonly string[] FeedSnapshotKeys = [.. FeedKeys, "feed"];
    private const string Control = "flywheel.control";

    protected virtual ValueTask<bool> ExecuteBatch(LibrarianBatch batch, CancellationToken token) => _database.Execute(batch, token);
    protected virtual ValueTask<bool> ExecuteCounterBatch(LibrarianBatch batch, IReadOnlyList<(long Timestamp, int State)> increments, CancellationToken token) =>
        throw new NotSupportedException();

    protected virtual ValueTask<string?> ReadControl(ILibrarianContainer control, string id, CancellationToken token) => control.GetItem(id, token);
    protected virtual ValueTask<string?[]> ReadControls(ILibrarianContainer control, string[] ids, CancellationToken token) => control.GetItems(ids, token);

    protected virtual ValueTask InitializeIndexes(CancellationToken token) => ValueTask.CompletedTask;

    protected virtual ValueTask BeforeOperation(CancellationToken token) => ValueTask.CompletedTask;

    /// <summary>Optionally reads claim counts and the supplied control documents in one atomic snapshot.
    /// A zero count completes the claim. A null snapshot uses the standard Librarian reads.</summary>
    protected virtual ValueTask<(int Pending, bool? Ordered, string?[] Revisions, string[]? Head)?> ReadClaimSnapshot(string[] controlIds, CancellationToken token) =>
        ValueTask.FromResult<(int, bool?, string?[], string[]?)?>(null);

    protected virtual async ValueTask<(int Pending, bool? Ordered, string?[] Revisions, string[]? Head, long? Timestamp)?> ReadTimedClaimSnapshot(
        string[] controlIds, CancellationToken token)
    {
        var snapshot = await ReadClaimSnapshot(controlIds, token).NoSync();
        return snapshot is { } s ? (s.Pending, s.Ordered, s.Revisions, s.Head, null) : null;
    }

    protected virtual ValueTask<LibrarianActivitySnapshot?> ReadActivitySnapshot(string queuedThrough, long liveThrough,
        string? sampleId, string? idleId, string[] controls, CancellationToken token) => new(result: null);

    private Task<T> ReadSnapshot<T>(CancellationToken token, Func<long, Task<T>> action, bool pointReadsOnly = false,
        string[]? controlIds = null, bool needsTime = true, [CallerMemberName] string operation = "") =>
        Mutate(token, action, lane: _readers, pointReadsOnly: pointReadsOnly, controlIds: controlIds, needsTime: needsTime, operation: operation);

    private async Task<T> Mutate<T>(CancellationToken cancellationToken, Func<long, Task<T>> action, bool publishChanges = true, StoreLane? lane = null, bool pointReadsOnly = false,
        string[]? controlIds = null, string? jobId = null, string[]? jobTables = null, Func<T>? emptyClaimResult = null, Func<CancellationToken, ValueTask<(bool Complete, T Result)>>? probe = null, bool needsTime = true, bool maintenance = false, [CallerMemberName] string operation = "")
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_operationTimeout);
        lane ??= _normal;
        if (Interlocked.Increment(ref lane.Pending) > 1024)
        {
            Interlocked.Decrement(ref lane.Pending);
            FlywheelStorageMetrics.Rejections.Add(1, new KeyValuePair<string, object?>("operation", operation));
            throw new TimeoutException("Flywheel storage admission queue is full.");
        }
        try
        {
            // Keep a single admission budget. Independent Redis leases can overlap, but
            // renewals for the same job must always serialize on the same session.
            StoreLane execution = lane;
            if (lane == _renewals && SupportsConcurrentRenewals && jobId is not null)
            {
                int index = StringComparer.Ordinal.GetHashCode(jobId) & (_renewalLanes.Length - 1);
                execution = LazyInitializer.EnsureInitialized(ref _renewalLanes[index], static () => new StoreLane(renewalOnly: true));
            }
            for (int attempt = 0; ; attempt++)
            {
                long waiting = System.Diagnostics.Stopwatch.GetTimestamp();
                using (await execution.Gate.Lock(deadline.Token).NoSync())
                {
                    _session.Value = execution.State;
                    FlywheelStorageMetrics.GateWait.Record(System.Diagnostics.Stopwatch.GetElapsedTime(waiting).TotalMilliseconds,
                        new KeyValuePair<string, object?>("operation", operation));
                    long started = System.Diagnostics.Stopwatch.GetTimestamp();
                    (bool committed, T result) = await TryMutate(deadline.Token, action, publishChanges, pointReadsOnly, controlIds, jobId, jobTables, emptyClaimResult, probe, needsTime, maintenance).NoSync();
                    FlywheelStorageMetrics.Duration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                        new KeyValuePair<string, object?>("operation", operation));
                    if (committed) return result;
                    FlywheelStorageMetrics.Conflicts.Add(1, new KeyValuePair<string, object?>("operation", operation));
                }
                if (attempt >= 127) throw new TimeoutException("Flywheel transaction repeatedly conflicted with another worker.");
                // Release the shared table state and gate so renewals can progress; retries share the operation deadline.
                // Spread repeated collisions on the same indexed queue head across timer ticks.
                // The first retry keeps the usual jitter. Cap subsequent windows at 40 ms.
                int window = emptyClaimResult is not null && SupportsIndexedRowGuards ? 10 << Math.Min(attempt, 2) : 10;
                await Task.Delay(Random.Shared.Next(1, window), deadline.Token).NoSync();
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            FlywheelStorageMetrics.Timeouts.Add(1, new KeyValuePair<string, object?>("operation", operation));
            throw new TimeoutException("Flywheel storage exceeded its operation deadline.", ex);
        }
        finally { Interlocked.Decrement(ref lane.Pending); }
    }

    private async Task<(bool Committed, T Result)> TryMutate<T>(CancellationToken ct, Func<long, Task<T>> action, bool publishChanges, bool pointReadsOnly, string[]? controlIds, string? jobId, string[]? jobTables, Func<T>? emptyClaimResult,
        Func<CancellationToken, ValueTask<(bool Complete, T Result)>>? probe, bool needsTime, bool maintenance)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await BeforeOperation(ct).NoSync();
        ILibrarianContainer control = await _database.GetContainer(Control, ct).NoSync();
        if (probe is not null)
        {
            var snapshot = await probe(ct).NoSync();
            if (snapshot.Complete) return (true, snapshot.Result);
        }
        var claim = emptyClaimResult is not null ? await ReadTimedClaimSnapshot(_claimControlIds, ct).NoSync() : null;
        Session.ClaimPending = claim?.Pending;
        Session.ClaimOrdered = claim?.Ordered;
        Session.ClaimHead = claim?.Head;
        if (claim?.Pending == 0) return (true, emptyClaimResult!());
        ILibrarianTable[] tables = Session.Tables;
        foreach (ILibrarianTable table in tables)
            table.Bind(_database, _stringIds, ct);
        try
        {
            Session.Token = ct;
            Session.NotifyServers = false;
            string?[]? controlValues = claim?.Revisions;
            Session.FeedKey = null;
            Session.FeedValue = null;
            long? sampledAt = claim?.Timestamp;
            if (SupportsDocumentSnapshots && controlIds == _sampleControlIds)
            {
                long timestamp = await _clock(ct).NoSync();
                sampledAt = timestamp;
                string sampleId = _samples.Id(timestamp / 1000 * 1000);
                string idleId = _idle.Id("latest");
                Session.Activity = await ReadActivitySnapshot(ScheduledUpperBound(timestamp), LiveThrough(timestamp), sampleId, idleId, _sampleControlIds, ct);
                if (Session.Activity is { } activity)
                {
                    controlValues = activity.Revisions;
                    _jobs.TrackScan();
                    _live.TrackScan();
                    _samples.TrackScan();
                    _samples.SeedRead(sampleId, activity.Sample);
                    _idle.SeedRead(idleId, activity.Idle);
                }
            }
            if (SupportsDocumentSnapshots && jobTables is not null && jobId is not null)
            {
                string[] controls = pointReadsOnly ? FormatId : controlIds ?? _controlIds;
                Session.FeedKey = publishChanges && jobTables != NodeTable ? FeedKeys[Shard(jobId)] : null;
                (controlValues, sampledAt) = await ReadJobDocuments(controls, jobTables, jobId, needsTime, Session.FeedKey, ct).NoSync();
            }
            else if (!pointReadsOnly && controlValues is null)
                controlValues = await ReadControls(control, controlIds ?? _controlIds, ct).NoSync();
            if (claim.HasValue)
            {
                // A ranked Redis snapshot already verified the scheduled count. Every
                // queue mutation changes dispatch, and point reads fence the selected job.
                // Unrelated completions and renewals need not invalidate this claim.
                if (!SupportsIndexedRowGuards || claim.Value.Head is null) _jobs.TrackScan();
                _dispatch.TrackScan();
                Session.DispatchRevision = claim.Value.Revisions[1];
            }
            Session.LifecycleRevision = !pointReadsOnly && (controlIds is null || controlIds[1] == "revision") ? controlValues?[1] : null;
            string? format = controlValues is null ? await ReadControl(control, "format", ct).NoSync() : controlValues[0];
            ValidateFormat(format);
            long now = sampledAt ?? (needsTime ? await _clock(ct).NoSync() : 0);
            T result = default!;
            InvalidDataException? inconsistent = null;
            try { result = await action(now).NoSync(); }
            catch (InvalidDataException ex) { inconsistent = ex; }
            if (Session.RetryClaim) return (false, default!);
            int writeCount = 0, touchedCount = 0;
            foreach (ILibrarianTable table in tables)
            {
                writeCount += table.WriteCount;
                if (table.Touched) touchedCount++;
            }
            // An empty maintenance pass only guides the drain loop. Concurrent changes are
            // picked up on the next pass. Validate every mutation and any suspected corruption.
            if (writeCount == 0 && inconsistent is null && Session.CounterIncrements is not { Count: > 0 } &&
                (maintenance || Session.Activity is { PruneLive: false, PruneSamples: false }))
                return (true, result);
            var writes = Session.Writes;
            var conditions = Session.Conditions;
            if (writeCount != 0) writes.EnsureCapacity(writeCount + touchedCount + 3);
            conditions.EnsureCapacity(touchedCount + 3);
            for (int i = 0; i < tables.Length; i++)
            {
                ILibrarianTable table = tables[i];
                if (!table.Touched) continue;
                table.AddWrites(writes);
                table.AddConditions(conditions, Control, pointReadsOnly ? null : controlValues, controlIds is null ? i + 2 : Array.IndexOf(controlIds, table.Name));
            }
            if (SupportsIndexedRowGuards && claim?.Head is not null && writeCount != 0)
            {
                // Keep the dispatch revision for ordering and the row for its index delta.
                _dispatch.AddScannedWriteConditions(conditions);
            }
            conditions.Add(new LibrarianCondition(Control, "format", format));
            if (_idle.Touched) conditions.Add(new LibrarianCondition(Control, "revision", Session.LifecycleRevision));
            if (inconsistent is not null)
            {
                if (await ExecuteBatch(new LibrarianBatch([], conditions), ct).NoSync())
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inconsistent).Throw();
                return (false, default!);
            }
            if (format is null && writeCount != 0) await InitializeIndexes(ct).NoSync();
            if (format != "5" && writeCount != 0) writes.Add(new LibrarianWrite(Control, "format", "5"));
            if (writes.Count != 0)
            {
                string next = Guid.NewGuid().ToString("N");
                foreach (ILibrarianTable table in tables)
                    if (table.WriteCount != 0) writes.Add(new LibrarianWrite(Control, table.Name, next));
                if (Session.CounterIncrements is { Count: > 0 })
                {
                    if (_history.WriteCount == 0) writes.Add(new LibrarianWrite(Control, _history.Name, next));
                    if (_live.WriteCount == 0) writes.Add(new LibrarianWrite(Control, _live.Name, next));
                }
                // Renewals update authoritative ownership without serializing on the shared notification feed.
                // They cannot make queued work eligible; dashboards read current lease details on demand.
                JobChange[] changes = publishChanges ? Changes() : [];
                if (changes.Length != 0)
                {
                    string feedKey = FeedKeys[Shard(changes[0].JobId ?? changes[0].Kind)];
                    string? previous = feedKey == Session.FeedKey ? Session.FeedValue : await ReadControl(control, feedKey, ct).NoSync();
                    string? previousId = previous is null ? null : JsonUtil.Deserialize<StoreRevisionId>(previous, LibraryJsonContext.Get<StoreRevisionId>())!.Revision;
                    writes.Add(new LibrarianWrite(Control, feedKey, JsonUtil.Serialize(new StoreRevision(next, previousId, changes), LibraryJsonContext.Get<StoreRevision>())!));
                    // One unconditional tip lets every idle watcher poll a single key.
                    writes.Add(new LibrarianWrite(Control, "feed", next));
                    conditions.Add(new LibrarianCondition(Control, feedKey, previous));
                }
                if (publishChanges && _jobs.WriteCount != 0) writes.Add(new LibrarianWrite(Control, "searchRevision", next));
                if (publishChanges && (_jobs.WriteCount != 0 || _policies.WriteCount != 0 || _rates.WriteCount != 0 || _schedules.WriteCount != 0))
                    writes.Add(new LibrarianWrite(Control, "revision", next));
            }
            // Even read-only results validate the revision: multiple reads are one optimistic snapshot.
            var batch = new LibrarianBatch(writes, conditions);
            var commit = Session.CounterIncrements is { Count: > 0 } increments
                ? ExecuteCounterBatch(batch, increments, ct) : ExecuteBatch(batch, ct);
            if (await commit.NoSync())
                return (true, result);
            return (false, default!);
        }
        finally
        {
            Session.ResetBatch();
            Session.CounterIncrements?.Clear();
            Session.FeedKey = null;
            Session.FeedValue = null;
            Session.Activity = null;
            Session.ClaimHead = null;
            Session.DispatchRevision = null;
            Session.RetryClaim = false;
            Session.Token = default;
            foreach (ILibrarianTable table in tables) table.Reset();
        }
    }
    private JobChange[] Changes()
    {
        bool schedules = _schedules.WriteCount != 0;
        bool servers = _nodes.WriteCount != 0 && Session.NotifyServers;
        if (_jobs.WriteCount == 0 && _logs.WriteCount == 0 && !schedules && !servers) return [];
        var changes = Session.Changes;
        if (_jobs.WriteCount != 0) _jobs.AddJobChanges(changes, "Job");
        if (_logs.WriteCount != 0) _logs.AddJobChanges(changes, "Logs");
        if (schedules) changes.Add(new JobChange("Schedules"));
        if (servers) changes.Add(new JobChange("Servers"));
        return changes.ToArray();
    }

    public IAsyncEnumerable<JobChange> Watch(CancellationToken cancellationToken = default) => _changeFeed.Watch(cancellationToken);

    protected virtual async ValueTask<string?[]?> ReadChangedFeed(ILibrarianContainer control, string[] keys, string? tip,
        bool previouslyChanged, CancellationToken token) =>
        await ReadControl(control, keys[^1], token).NoSync() == tip ? null : await ReadControls(control, keys, token).NoSync();

    private async IAsyncEnumerable<JobChange> PollChanges([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ILibrarianContainer control;
        string?[] previous;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(_operationTimeout);
            using (await _normal.Gate.Lock(deadline.Token).NoSync())
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                await BeforeOperation(deadline.Token).NoSync();
                control = await _database.GetContainer(Control, deadline.Token).NoSync();
            }
            previous = await ReadControls(control, FeedSnapshotKeys, deadline.Token).NoSync();
        }
        yield return JobChange.Resync;
        bool active = false;
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).NoSync();
            if (_disposed) yield break;
            // The feed has no shared table bindings; a stalled subscription must not block lease renewal.
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            read.CancelAfter(_operationTimeout);
            var current = await ReadChangedFeed(control, FeedSnapshotKeys, previous[^1], active, read.Token).NoSync();
            active = current is not null;
            if (current is null) continue;
            int changed = -1;
            for (int i = 0; i < FeedKeys.Length; i++)
            {
                if (previous[i] == current[i]) continue;
                if (changed >= 0) { changed = -2; break; }
                changed = i;
            }
            string? before = changed >= 0 ? previous[changed] : null;
            string? after = changed >= 0 ? current[changed] : null;
            previous = current;
            StoreRevision? entry = after is null ? null : JsonUtil.Deserialize<StoreRevision>(after, LibraryJsonContext.Get<StoreRevision>());
            string? previousId = before is null ? null : JsonUtil.Deserialize<StoreRevisionId>(before, LibraryJsonContext.Get<StoreRevisionId>())!.Revision;
            if (entry is null || entry.Previous != previousId) yield return JobChange.Resync;
            else foreach (JobChange change in entry.Changes) yield return change;
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        await _changeFeed.DisposeAsync();
        using (await _normal.Gate.Lock().NoSync())
        using (await _completions.Gate.Lock().NoSync())
        using (await _renewals.Gate.Lock().NoSync())
        using (await _heartbeats.Gate.Lock().NoSync())
        using (await _readers.Gate.Lock().NoSync())
        {
            if (_disposed) return;
            _disposed = true;
            // New attempts check _disposed inside their gate. Drain attempts that
            // passed that check before releasing the underlying database.
            for (int i = 0; i < _renewalLanes.Length; i++)
            {
                if (Volatile.Read(ref _renewalLanes[i]) is { } lane)
                    using (await lane.Gate.Lock().NoSync()) { }
            }
            _searchLimit.Dispose();
            if (_ownsDatabase) await _database.DisposeAsync().NoSync();
        }
    }
}
