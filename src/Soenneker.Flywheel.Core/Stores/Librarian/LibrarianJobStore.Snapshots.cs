using Soenneker.Extensions.ValueTask;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore
{
    protected virtual bool SupportsDocumentSnapshots => false;

    /// <summary>Reads the named Librarian documents in one atomic snapshot, in request order.</summary>
    protected virtual ValueTask<string?[]> ReadDocuments(string[] containers, string[] ids, CancellationToken token) =>
        throw new NotSupportedException();

    protected virtual async ValueTask<(string?[] Values, long? Timestamp)> ReadTimedDocuments(string[] containers, string[] ids, CancellationToken token) =>
        (await ReadDocuments(containers, ids, token).NoSync(), null);

    protected virtual ValueTask<(string?[] Values, long? Timestamp)> ReadRenewalDocuments(string id, CancellationToken token) =>
        ReadTimedDocuments([Control, "flywheel.jobs", "flywheel.running"], ["format", id, id], token);

    protected virtual ValueTask<long?> ReadCount(string container, string? path, object? minimum, object? maximum, CancellationToken token) =>
        new(result: null);

    private async ValueTask<(bool Complete, long Result)> ProbeCount(string table, string? path, object? min, object? max, CancellationToken ct)
    {
        long? count = await ReadCount(table, path, min, max, ct);
        return (count.HasValue, count.GetValueOrDefault());
    }

    private Task<T?> ReadItem<T>(string id, Func<LibrarianSession, LibrarianTable<string, T>> table, CancellationToken token,
        [System.Runtime.CompilerServices.CallerMemberName] string operation = "") where T : class
    {
        return Mutate(token, async _ => await table(Session).Get(id), lane: _readers, pointReadsOnly: true,
            probe: SupportsDocumentSnapshots ? Snapshot : null, needsTime: false, operation: operation);

        async ValueTask<(bool Complete, T? Result)> Snapshot(CancellationToken ct)
        {
            var rows = await ReadDocuments([Control, table(Session).Name], ["format", _stringIds.Get(id)], ct);
            ValidateFormat(rows[0]);
            return (true, LibrarianTable<string, T>.DecodeEntry(id, rows[1])?.Value);
        }
    }

    private static void ValidateFormat(string? format)
    {
        if (format is not (null or "4" or "5")) throw new InvalidDataException("Unsupported Flywheel Librarian format.");
    }

    private static readonly string[] FormatId = ["format"];
    private static readonly string[] JobsControls = ["format", "flywheel.jobs"];
    private static readonly string[] ServerControls = ["format", "flywheel.nodes", "flywheel.jobs"];
    private static readonly string[] NodesControls = ["format", "flywheel.nodes"];
    private static readonly string[] LiveControls = ["format", "revision", "flywheel.live", "flywheel.samples"];
    private static readonly string[] HistoryControls = ["format", "flywheel.history"];
    private static readonly string[] ManualControls = ["format", "flywheel.manualJobs"];
    private static readonly string[] ScheduleControls = ["format", "flywheel.schedules"];
    private static readonly string[] RenewalTables = ["flywheel.jobs", "flywheel.running"];
    private static readonly string[] JobTable = ["flywheel.jobs"];
    private static readonly string[] NodeTable = ["flywheel.nodes"];
    private static readonly string[] QueueTables = ["flywheel.jobs", "flywheel.dispatch"];
    private static readonly string[] AppendLogTables = ["flywheel.jobs", "flywheel.logs"];
    private static readonly string[] FinishTables = ["flywheel.jobs", "flywheel.running", "flywheel.dispatch", "flywheel.dependents"];
    private static readonly string[] TerminalFinishTables = ["flywheel.jobs", "flywheel.running", "flywheel.dependents"];
    private static readonly string[] InsertTables = ["flywheel.jobs", "flywheel.payloads", "flywheel.dispatch"];

    private long _serverClockOffset;

    private async ValueTask<(string?[] Values, long? Timestamp)> ReadJobDocuments(string[] controls, string[] jobTables, string jobId,
        bool readTime, string? feed, CancellationToken ct)
    {
        string id = _stringIds.Get(jobId);
        if (jobTables == RenewalTables && controls == FormatId && feed is null && readTime)
        {
            var renewal = await ReadRenewalDocuments(id, ct).NoSync();
            _jobs.SeedRead(id, renewal.Values[1]);
            _running.SeedRead(id, renewal.Values[2]);
            return renewal;
        }
        int jobOffset = controls.Length + (feed is null ? 0 : 1);
        int extra = jobOffset + jobTables.Length;
        long? transitionAt = null;
        bool prefetchRank = jobTables == FinishTables || jobTables == InsertTables;
        bool prefetchCounters = (prefetchRank || jobTables == TerminalFinishTables) && !UsesAtomicCounters;
        int rankIndex = extra + (prefetchCounters ? 2 : 0);
        int length = rankIndex + (prefetchRank ? 1 : 0);
        var containers = new string[length];
        var ids = new string[length];
        Array.Fill(containers, Control, 0, jobOffset);
        controls.CopyTo(ids, 0);
        if (feed is not null) ids[controls.Length] = feed;
        jobTables.CopyTo(containers, jobOffset);
        Array.Fill(ids, id, jobOffset, jobTables.Length);
        if (prefetchCounters)
        {
            containers[extra] = _history.Name;
            containers[extra + 1] = _live.Name;
            transitionAt = _time.GetUtcNow().ToUnixTimeMilliseconds() + Volatile.Read(ref _serverClockOffset);
            SetBucketIds(transitionAt.Value);
        }
        if (prefetchRank)
        {
            containers[rankIndex] = _metadata.Name;
            ids[rankIndex] = _metadata.Id("queueBack");
        }
        string?[] values;
        if (readTime)
        {
            // The estimate selects keys only. Lease decisions and writes use primary time.
            var snapshot = await ReadTimedDocuments(containers, ids, ct).NoSync();
            long actual = snapshot.Timestamp ?? await _clock(ct).NoSync();
            values = snapshot.Values;
            if (transitionAt is long estimated)
            {
                Volatile.Write(ref _serverClockOffset, actual - _time.GetUtcNow().ToUnixTimeMilliseconds());
                if (estimated / 1000 != actual / 1000)
                {
                    SetBucketIds(actual);
                    values = await ReadDocuments(containers, ids, ct).NoSync();
                }
            }
            transitionAt = actual;
        }
        else values = await ReadDocuments(containers, ids, ct).NoSync();
        if (feed is not null) Session.FeedValue = values[controls.Length];
        foreach (ILibrarianTable table in Session.Tables)
        {
            int index = Array.IndexOf(jobTables, table.Name);
            if (index >= 0) table.SeedRead(id, values[jobOffset + index]);
        }
        if (prefetchCounters)
        {
            _history.SeedRead(ids[extra], values[extra]);
            _live.SeedRead(ids[extra + 1], values[extra + 1]);
        }
        if (prefetchRank) _metadata.SeedRead(ids[rankIndex], values[rankIndex]);
        return (values, transitionAt);

        void SetBucketIds(long timestamp)
        {
            int shard = Shard(jobId);
            ids[extra] = _history.Id(timestamp / 300000 * 300000 + shard);
            ids[extra + 1] = _live.Id(timestamp / 1000 * 1000 + shard);
        }
    }
}
