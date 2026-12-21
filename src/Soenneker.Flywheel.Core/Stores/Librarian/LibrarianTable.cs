using Soenneker.Extensions.ValueTask;
using Soenneker.Hashing.Sha256;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Abstractions.Transactions;
using Soenneker.Librarian.Abstractions.Serialization;
using Soenneker.Librarian.Abstractions.Queries;
using System.Linq.Expressions;
using Soenneker.Utils.Json;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Flywheel.Communication.Enums;
using System.Text.Json;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

// Raw reads and writes belong to one optimistic attempt and are discarded before every retry.
internal sealed class LibrarianTable<TKey, TValue>(string name, bool immutableValues = false) : ILibrarianTable
    where TKey : notnull
{
    static LibrarianTable() => LibrarianJson.Register(LibraryJsonContext.Get<LibrarianEntry<TKey, TValue>>());

    private static readonly Sha256HashingUtil Hash = new();
    private readonly Dictionary<string, string?> _writes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _reads = new(StringComparer.Ordinal);
    private readonly Dictionary<TKey, string> _ids = new();
    private ILibrarianDatabase _database = null!;
    private LibrarianStringIds _stringIds = null!;
    private volatile ILibrarianContainer? _container;
    private Task<ILibrarianContainer>? _opening;
    private CancellationToken _token;
    public string Name { get; } = "flywheel." + name;
    public int WriteCount => _writes.Count;
    public void AddWrites(List<LibrarianWrite> writes)
    {
        foreach ((string id, string? value) in _writes) writes.Add(new LibrarianWrite(Name, id, value));
    }
    internal void AddScannedWriteConditions(List<LibrarianCondition> conditions)
    {
        foreach (string id in _writes.Keys)
        {
            if (_reads.TryGetValue(id, out string? raw) || _prefetched?.TryGetValue(id, out raw) == true)
                conditions.Add(new LibrarianCondition(Name, id, raw));
        }
    }

    public void AddJobChanges(HashSet<JobChange> changes, string kind)
    {
        foreach (var (key, id) in _ids)
            if (key is string jobId && _writes.TryGetValue(id, out string? raw))
                changes.Add(raw is null ? JobChange.Resync : new JobChange(kind, jobId));
    }

    public bool Touched { get; private set; }
    private bool _scanned;
    public void TrackScan()
    {
        Touched = true;
        _scanned = true;
    }

    public void AddConditions(List<LibrarianCondition> conditions, string controlContainer, string?[]? revisions, int index)
    {
        if (_scanned)
        {
            if (revisions is null || index < 0) throw new InvalidOperationException("An indexed scan requires table revision tracking.");
            conditions.Add(new LibrarianCondition(controlContainer, Name, revisions[index]));
        }
        else
        {
            foreach ((string id, string? raw) in _reads)
            {
                // The owning job is fenced and its immutable payload shares its lifetime.
                // Only a payload write needs to send the original value back to the provider.
                if (!immutableValues || _writes.ContainsKey(id))
                    conditions.Add(new LibrarianCondition(Name, id, raw));
            }
        }
    }

    public async ValueTask<IQueryable<LibrarianEntry<TKey, TValue>>> Query()
    {
        if (_writes.Count != 0) throw new InvalidOperationException("Queries must precede writes to the queried table.");
        Touched = true; _scanned = true;
        var container = await GetContainer().NoSync();
        return container.BuildQueryable<LibrarianEntry<TKey, TValue>>();
    }

    public ValueTask<LibrarianEntry<TKey, TValue>?> First(IQueryable<LibrarianEntry<TKey, TValue>> query) =>
        query.FirstOrDefault(_token);

    // Heartbeat utilization is a sample at read time. Concurrent claims or renewals may change it immediately.
    public async ValueTask<int> ObserveCount(Expression<Func<LibrarianEntry<TKey, TValue>, bool>> predicate)
    {
        var container = await GetContainer().NoSync();
        return await container.BuildQueryable<LibrarianEntry<TKey, TValue>>().Count(predicate, _token).NoSync();
    }

    public async ValueTask<int> Count(Expression<Func<LibrarianEntry<TKey, TValue>, bool>> predicate)
    {
        var query = await Query().NoSync();
        return await query.Count(predicate, _token).NoSync();
    }

    internal string Id(TKey key)
    {
        if (_ids.TryGetValue(key, out string? id)) return id;
        id = typeof(TKey) == typeof(string) && key is string text ? _stringIds.Get(text) :
            Hash.Hash(JsonUtil.Serialize(key, LibraryJsonContext.Get<TKey>())!);
        _ids.Add(key, id);
        return id;
    }

    private Dictionary<string, string?>? _prefetched;
    public void SeedRead(string id, string? raw) => (_prefetched ??= new(StringComparer.Ordinal)).TryAdd(id, raw);

    public void Bind(ILibrarianDatabase database, LibrarianStringIds stringIds, CancellationToken token)
    {
        _database = database;
        _stringIds = stringIds;
        _token = token;
    }

    private ValueTask<ILibrarianContainer> GetContainer()
    {
        if (_container is { } ready) return ValueTask.FromResult(ready);
        lock (_ids)
        {
            if (_container is { } opened) return ValueTask.FromResult(opened);
            if (_opening is not null) return new ValueTask<ILibrarianContainer>(_opening);
            var pending = _database.GetContainer(Name, _token);
            if (pending.IsCompletedSuccessfully)
                return ValueTask.FromResult(_container = pending.Result);
            _opening = pending.AsTask();
            return new ValueTask<ILibrarianContainer>(_opening);
        }
    }

    public void Reset()
    {
        _container = null;
        _opening = null;
        _writes.Clear();
        _reads.Clear();
        _prefetched?.Clear();
        _ids.Clear();
        Touched = false;
        _scanned = false;
    }

    private async ValueTask<string?> Read(string id)
    {
        Touched = true;
        _token.ThrowIfCancellationRequested();
        if (_writes.TryGetValue(id, out string? value) || _reads.TryGetValue(id, out value)) return value;
        if (_prefetched is null || !_prefetched.Remove(id, out value))
        {
            var container = await GetContainer().NoSync();
            value = await container.GetItem(id, _token).NoSync();
        }
        _reads.Add(id, value);
        return value;
    }

    public async ValueTask Set(TKey key, TValue value)
    {
        _token.ThrowIfCancellationRequested();
        string id = Id(key);
        string? order = value is JobRecord job ? SortKey(long.MaxValue - job.UpdatedAt, job.Id) : null;
        bool active = value is Schedule { DueAt: not null };
        if (value is Schedule schedule) order = SortKey(schedule.DueAt ?? long.MaxValue, key.ToString()!);
        string? scheduled = value is JobRecord { State: var state } pending && state == JobState.Scheduled ? SortKey(pending.DueAt, pending.Id) : null;
        long? completedAt = value is JobRecord completed && (completed.State == JobState.Succeeded || completed.State == JobState.Cancelled || completed.State == JobState.DeadLettered)
            ? completed.CompletedAt : null;
        string serialized = JsonUtil.Serialize(new LibrarianEntry<TKey, TValue>(key, value, order, scheduled, completedAt, active, value is JobRecord board ? (board.State == JobState.Running ? "0" : "1") + order : null), LibraryJsonContext.Get<LibrarianEntry<TKey, TValue>>())!;
        if (await Read(id).NoSync() != serialized)
        {
            if (_reads.TryGetValue(id, out string? original) && original == serialized) _writes.Remove(id);
            else _writes[id] = serialized;
        }

    }

    public async ValueTask<LibrarianEntry<TKey, TValue>?> GetEntry(TKey key)
    {
        string? raw = await Read(Id(key)).NoSync();
        return DecodeEntry(key, raw);
    }

    internal static LibrarianEntry<TKey, TValue>? DecodeEntry(TKey key, string? raw)
    {
        if (raw is null) return null;
        var entry = Decode(raw);
        if (!EqualityComparer<TKey>.Default.Equals(key, entry.Key)) throw new InvalidDataException("Librarian document key mismatch.");
        return entry;
    }

    internal static LibrarianEntry<TKey, TValue> Decode(string raw) =>
        JsonUtil.Deserialize<LibrarianEntry<TKey, TValue>>(raw, LibraryJsonContext.Get<LibrarianEntry<TKey, TValue>>()) ?? throw new InvalidDataException("Invalid Flywheel document.");

    public async ValueTask<TValue?> Get(TKey key) => await GetEntry(key).NoSync() is { } entry ? entry.Value : default;

    public async ValueTask<TProjection?[]> GetMany<TProjection>(IReadOnlyList<TKey> keys)
    {
        if (keys.Count == 0) return [];
        Touched = true;
        bool fresh = _ids.Count == 0;
        _ids.EnsureCapacity(keys.Count);
        _reads.EnsureCapacity(keys.Count);
        var ids = new string[keys.Count];
        for (int i = 0; i < keys.Count; i++)
            ids[i] = Id(keys[i]);

        if (fresh && _ids.Count == keys.Count)
        {
            // Every key is new and distinct, so the full ID array is already the batch.
            var container = await GetContainer().NoSync();
            string?[] raw = await container.GetItems(ids, _token).NoSync();
            for (int i = 0; i < ids.Length; i++) _reads.TryAdd(ids[i], raw[i]);
        }
        else
        {
            HashSet<string>? missing = null;
            foreach (string id in ids)
                if (!_writes.ContainsKey(id) && !_reads.ContainsKey(id)) (missing ??= new(StringComparer.Ordinal)).Add(id);
            if (missing is not null)
            {
                string[] requested = missing.ToArray();
                var container = await GetContainer().NoSync();
                string?[] raw = await container.GetItems(requested, _token).NoSync();
                for (int i = 0; i < requested.Length; i++) _reads.Add(requested[i], raw[i]);
            }
        }
        var result = new TProjection?[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            _token.ThrowIfCancellationRequested();
            string? raw = _writes.TryGetValue(ids[i], out string? staged) ? staged : _reads[ids[i]];
            if (raw is null) continue;
            var entry = JsonUtil.Deserialize(raw, LibraryJsonContext.Get<LibrarianEntry<TKey, TProjection>>())
                ?? throw new InvalidDataException("Invalid Flywheel document.");
            if (!EqualityComparer<TKey>.Default.Equals(keys[i], entry.Key)) throw new InvalidDataException("Librarian document key mismatch.");
            result[i] = entry.Value;
        }
        return result;
    }
    public async ValueTask<bool> ContainsKey(TKey key) => await Read(Id(key)).NoSync() is not null;

    public async ValueTask<bool> TryAdd(TKey key, TValue value)
    {
        if (await ContainsKey(key).NoSync()) return false;
        await Set(key, value).NoSync();
        return true;
    }

    public async ValueTask<bool> Remove(TKey key)
    {
        string id = Id(key);
        if (await Read(id).NoSync() is null) return false;
        _writes[id] = null;
        return true;
    }

    public void RemoveScannedEntry(TKey key)
    {
        if (!_scanned) throw new InvalidOperationException("Removing a scanned entry requires a table revision check.");
        _writes[Id(key)] = null;
    }

    public async ValueTask<List<TValue>> Find(string field, object? value)
    {
        var entries = await FindEntries("value." + field, value).NoSync();
        var result = new List<TValue>(entries.Count);
        for (int i = 0; i < entries.Count; i++) result.Add(entries[i].Value);
        return result;
    }

    public async ValueTask<TValue?> FindFirst(string field, string value)
    {
        Touched = true; _scanned = true;
        string path = "value." + field;
        var container = await GetContainer().NoSync();
        await container.EnsureIndex(path, _token).NoSync();
        var page = await container.FindByIndex<LibrarianEntry<TKey, TValue>>(path, value, take: _writes.Count + 1,
            cancellationToken: _token).NoSync();
        foreach (var entry in page.Items)
            if (!_writes.ContainsKey(Id(entry.Key))) return entry.Value;
        foreach (string? raw in _writes.Values)
        {
            if (raw is null) continue;
            using var json = JsonDocument.Parse(raw);
            if (json.RootElement.GetProperty("value").TryGetProperty(field, out var element) &&
                element.ValueKind == JsonValueKind.String && element.ValueEquals(value)) return Decode(raw).Value;
        }
        return default;
    }

    public async ValueTask<bool> Any(string field, string value)
    {
        Touched = true; _scanned = true;
        string path = "value." + field;
        var container = await GetContainer().NoSync();
        await container.EnsureIndex(path, _token).NoSync();
        // Staged writes can hide at most this many persisted matches. One extra match proves existence.
        var page = await container.FindByIndex<LibrarianEntry<TKey, TValue>>(path, value, take: _writes.Count + 1,
            cancellationToken: _token).NoSync();
        for (int i = 0; i < page.Items.Count; i++)
            if (!_writes.ContainsKey(Id(page.Items[i].Key))) return true;
        foreach (string? raw in _writes.Values)
        {
            if (raw is null) continue;
            using var json = JsonDocument.Parse(raw);
            if (json.RootElement.GetProperty("value").TryGetProperty(field, out var element) &&
                element.ValueKind == JsonValueKind.String && element.ValueEquals(value)) return true;
        }
        return false;
    }

    public async ValueTask<IReadOnlyList<LibrarianEntry<TKey, TValue>>> FindEntries(string path, object? value)
    {
        Touched = true; _scanned = true;
        var container = await GetContainer().NoSync();
        await container.EnsureIndex(path, _token).NoSync();
        // Keep indexed reads on the same serialization contract as raw reads and writes.
        var page = await container.FindByIndex<LibrarianEntry<TKey, TValue>>(path, value, take: int.MaxValue,
            cancellationToken: _token).NoSync();
        if (_writes.Count == 0) return page.Items;
        var result = new List<LibrarianEntry<TKey, TValue>>(page.Items.Count + _writes.Count);
        // Apply only this transaction's overlay to indexed results.
        foreach (var entry in page.Items)
        {
            if (!_writes.ContainsKey(Id(entry.Key))) result.Add(entry);
        }
        using var expected = System.Text.Json.JsonDocument.Parse(JsonUtil.Serialize(value, LibraryJsonContext.Get<object?>())!);
        foreach (string? raw in _writes.Values)
            if (raw is not null)
            {
                using var json = System.Text.Json.JsonDocument.Parse(raw);
                var element = json.RootElement;
                foreach (Range range in path.AsSpan().Split('.'))
                    element = element.GetProperty(path.AsSpan()[range]);
                if (System.Text.Json.JsonElement.DeepEquals(element, expected.RootElement)) result.Add(Decode(raw));
            }
        return result;
    }

    public async ValueTask<List<TKey>> GetKeys() => (await GetAll().NoSync()).ConvertAll(static p => p.Key);
    public async ValueTask<List<TValue>> GetValues()
    {
        Touched = true; _scanned = true;
        var container = await GetContainer().NoSync();
        var items = await container.GetAllItems(_token).NoSync();
        var result = new List<TValue>(items.Count + _writes.Count);
        foreach (string raw in items)
        {
            var entry = Decode(raw);
            if (_writes.Count == 0 || !_writes.ContainsKey(Id(entry.Key))) result.Add(entry.Value);
        }
        foreach (string? raw in _writes.Values)
            if (raw is not null) result.Add(Decode(raw).Value);
        return result;
    }
    public async ValueTask<List<KeyValuePair<TKey, TValue>>> GetAll()
    {
        Touched = true; _scanned = true;
        var result = new List<KeyValuePair<TKey, TValue>>();
        var container = await GetContainer().NoSync();
        var items = await container.GetAllItems(_token).NoSync();
        result.EnsureCapacity(items.Count + _writes.Count);
        foreach (string raw in items)
        {
            var entry = Decode(raw);
            if (_writes.Count == 0 || !_writes.ContainsKey(Id(entry.Key))) result.Add(new KeyValuePair<TKey, TValue>(entry.Key, entry.Value));
        }
        foreach (string? raw in _writes.Values)
            if (raw is not null)
            {
                var entry = Decode(raw);
                result.Add(new KeyValuePair<TKey, TValue>(entry.Key, entry.Value));
            }
        return result;
    }

    private static string SortKey(long timestamp, string id)
    {
        int numberLength = timestamp < 0 ? 20 : 19;
        return string.Create(numberLength + 1 + id.Length, (timestamp, id, numberLength), static (destination, state) =>
        {
            state.timestamp.TryFormat(destination, out _, "D19", System.Globalization.CultureInfo.InvariantCulture);
            destination[state.numberLength] = ':';
            state.id.AsSpan().CopyTo(destination[(state.numberLength + 1)..]);
        });
    }

    public ValueTask<IReadOnlyList<LibrarianEntry<TKey, TValue>>> Range(string path, object? minimum = null,
        object? maximum = null, bool descending = false, int skip = 0, int take = int.MaxValue, bool validateRange = true) =>
        Range<TValue>(path, minimum, maximum, descending, skip, take, validateRange);

    public async ValueTask<IReadOnlyList<LibrarianEntry<TKey, TProjection>>> Range<TProjection>(string path, object? minimum = null,
        object? maximum = null, bool descending = false, int skip = 0, int take = int.MaxValue, bool validateRange = true)
    {
        Touched = true;
        if (validateRange) _scanned = true;
        var container = await GetContainer().NoSync();
        await container.EnsureIndex(path, _token).NoSync();
        // Paged reads cannot include an uncommitted overlay: callers use them before staging writes.
        if (_writes.Count != 0) throw new InvalidOperationException("Range queries must precede writes to the queried table.");
        LibrarianJson.Register(LibraryJsonContext.Get<LibrarianEntry<TKey, TProjection>>());
        var page = await container.FindRangeByIndex<LibrarianEntry<TKey, TProjection>>(path, minimum, maximum,
            descending, skip, take, _token).NoSync();
        return page.Items;
    }

    public async ValueTask<int> CountRange(string path, object? minimum = null, object? maximum = null, bool validateRange = true)
    {
        if (_writes.Count != 0) throw new InvalidOperationException("Range counts must precede writes to the queried table.");
        Touched = true;
        if (validateRange) _scanned = true;
        var container = await GetContainer().NoSync();
        await container.EnsureIndex(path, _token).NoSync();
        return await container.CountRangeByIndex(path, minimum, maximum, _token).NoSync();
    }

    public ValueTask<int> Count(string field, object? value) => CountEntries("value." + field, value);

    public async ValueTask<int> CountEntries(string path, object? value)
    {
        if (_writes.Count != 0) return (await FindEntries(path, value).NoSync()).Count;
        Touched = true; _scanned = true;
        var container = await GetContainer().NoSync();
        await container.EnsureIndex(path, _token).NoSync();
        return await container.CountByIndex(path, value, _token).NoSync();
    }

    public async ValueTask<int> CountAll()
    {
        Touched = true; _scanned = true;
        var container = await GetContainer().NoSync();
        int count = await container.CountItems(_token).NoSync();
        foreach ((string id, string? value) in _writes)
        {
            // Set and Remove capture the original raw value before staging a change.
            if (_reads[id] is null && value is not null) count++;
            else if (_reads[id] is not null && value is null) count--;
        }
        return count;
    }

}
