using Soenneker.Extensions.ValueTask;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore
{
    protected virtual bool SupportsDocumentSnapshots => false;

    /// <summary>Reads the named Librarian documents in one atomic snapshot, in request order.</summary>
    protected virtual ValueTask<string?[]> ReadDocuments(string[] containers, string[] ids, CancellationToken token) =>
        throw new NotSupportedException();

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
            probe: SupportsDocumentSnapshots ? Snapshot : null, operation: operation);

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
    private static readonly string[] RenewalTables = ["flywheel.jobs", "flywheel.running"];
    private static readonly string[] AppendLogTables = ["flywheel.jobs", "flywheel.logs"];
    private static readonly string[] FinishTables = ["flywheel.jobs", "flywheel.running", "flywheel.dispatch", "flywheel.dependents"];
    private static readonly string[] TerminalFinishTables = ["flywheel.jobs", "flywheel.running", "flywheel.dependents"];
    private static readonly string[] InsertTables = ["flywheel.jobs", "flywheel.payloads", "flywheel.dispatch"];

    private async ValueTask<string?[]> ReadJobDocuments(string[] controls, string[] jobTables, string jobId, long? transitionAt, string? feed, CancellationToken ct)
    {
        string id = _stringIds.Get(jobId);
        int extra = controls.Length + jobTables.Length;
        bool prefetchRank = transitionAt.HasValue && jobTables != TerminalFinishTables;
        int length = extra + (transitionAt.HasValue ? 2 : 0) + (prefetchRank ? 1 : 0) + (feed is null ? 0 : 1);
        var containers = new string[length];
        var ids = new string[length];
        Array.Fill(containers, Control, 0, controls.Length);
        controls.CopyTo(ids, 0);
        jobTables.CopyTo(containers, controls.Length);
        Array.Fill(ids, id, controls.Length, jobTables.Length);
        if (transitionAt is long now)
        {
            int shard = Shard(jobId);
            containers[extra] = _history.Name;
            ids[extra] = _history.Id(now / 300000 * 300000 + shard);
            containers[extra + 1] = _live.Name;
            ids[extra + 1] = _live.Id(now / 1000 * 1000 + shard);
            if (prefetchRank)
            {
                containers[extra + 2] = _metadata.Name;
                ids[extra + 2] = _metadata.Id("queueBack");
            }
        }
        if (feed is not null) { containers[^1] = Control; ids[^1] = feed; }
        var values = await ReadDocuments(containers, ids, ct).NoSync();
        foreach (ILibrarianTable table in Session.Tables)
        {
            int index = Array.IndexOf(jobTables, table.Name);
            if (index >= 0) table.SeedRead(id, values[controls.Length + index]);
        }
        if (transitionAt.HasValue)
        {
            _history.SeedRead(ids[extra], values[extra]);
            _live.SeedRead(ids[extra + 1], values[extra + 1]);
            if (prefetchRank) _metadata.SeedRead(ids[extra + 2], values[extra + 2]);
        }
        return values;
    }
}
