using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader(string storageNamespace, string keyPrefix, Func<CancellationToken, ValueTask<IDatabase>> database)
{
    // Each key belongs to the same Librarian namespace slot. This script only reads
    // Librarian's format 4/5 layout. Librarian still owns index creation and all writes.
    private const string Script = $$"""
        local pending = redis.call('SCARD', KEYS[1])
        local revisions, format
        if pending > 0 and KEYS[7] == KEYS[8] then
            revisions = redis.call('HMGET', KEYS[7], unpack(ARGV, 6))
            format = revisions[1]
        else
            format = redis.call('HGET', KEYS[7], '{{FormatField}}')
        end
        if format and format ~= '4' and format ~= '5' then return {-1} end
        if redis.call('SISMEMBER', KEYS[3], 'value.state') == 0 then
            if pending == 0 and redis.call('SCARD', KEYS[2]) == 0 then return {0} end
            return false
        end
        if pending ~= redis.call('ZLEXCOUNT', KEYS[4], ARGV[1], ARGV[2]) then return {-2} end
        if pending == 0 then return {0} end
        local ordered = -1
        if redis.call('SISMEMBER', KEYS[5], 'value.order') == 1 then
            ordered = 0
            if redis.call('ZLEXCOUNT', KEYS[6], ARGV[3], ARGV[4]) == pending then ordered = 1 end
        end
        if not revisions then
            revisions = {format}
            for i = 8, #KEYS - 2 do revisions[#revisions + 1] = redis.call('HGET', KEYS[i], ARGV[i-1]) end
        end
        if ordered ~= 1 then return {pending, ordered, revisions} end
        local members = redis.call('ZRANGEBYLEX', KEYS[6], ARGV[3], ARGV[4], 'LIMIT', 0, 16)
        local function id(member) return string.sub(member, string.find(member, '!', 1, true) + 1) end
        -- The prior second member is a key hint only. Recheck the live ordering
        -- and read the current document in this same snapshot before using it.
        if members[1] and ARGV[5] .. id(members[1]) == KEYS[#KEYS] then
            local row = redis.call('HGET', KEYS[#KEYS], 'json')
            if row then return {pending, ordered, revisions, members[2] and id(members[2]) or false, row, 1} end
        end
        for i, member in ipairs(members) do members[i] = id(member) end
        return {pending, ordered, revisions, redis.call('GET', KEYS[#KEYS-1]), members}
        """;

    private const string ReadHeadScript = """
        if (redis.call('GET', KEYS[1]) or '') ~= ARGV[1] then return false end
        local rows = {}
        for i = 2, #KEYS do
            rows[i-1] = redis.call('HGET', KEYS[i], 'json')
            if rows[i-1] == false then return false end
        end
        return rows
        """;

    private static readonly RedisValue[] Bounds = CreateBounds();
    private RedisValue[]? _claimArgs;
    private string? _dispatchDocuments;
    private volatile string? _expectedHead;
    private volatile string? _lastScheduled;
    internal void RememberScheduled(string documentId) => _lastScheduled = RedisIndexValue.KeySegment(documentId.ToUpperInvariant());
    private volatile int _headDepth = 16;
    internal void SetHeadDepth(int depth) => _headDepth = depth;
    private RedisKey[]? _keys;

    private readonly string _prefix = RedisIndexValue.KeySegment(FlywheelRedisOptions.StoragePrefix(keyPrefix)) + ":{" + RedisIndexValue.KeySegment(storageNamespace) + "}:containers:";
    private readonly Lazy<RedisLibrarianDatabase> _source = new(() => new(storageNamespace, database, FlywheelRedisOptions.StoragePrefix(keyPrefix)));
    internal RedisLibrarianDatabase Database => _source.Value;
    internal bool ReadsFrom(RedisLibrarianDatabase source) => _source.IsValueCreated && ReferenceEquals(_source.Value, source);

    internal async ValueTask<(int Pending, bool? Ordered, string?[] Revisions, string[]? Head)?> Read(string[] controlIds, CancellationToken token)
    {
        RedisKey[] template = _keys ??= CreateKeys(controlIds);
        string documentPrefix = _dispatchDocuments ??= _prefix + "flywheel.dispatch:document:";
        RedisKey[] keys = template;
        int depth = _headDepth;
        if (depth == 1 && (_expectedHead ?? _lastScheduled) is { } expected)
        {
            keys = (RedisKey[])template.Clone();
            keys[^1] = documentPrefix + expected;
        }
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        RedisResult response = await store.ScriptEvaluateAsync(Script, keys, _claimArgs ??= [.. Bounds, documentPrefix, .. controlIds.Select(ControlField)]).WaitAsync(token).ConfigureAwait(false);
        if (response.IsNull) return null;
        var parts = (RedisResult[])response!;
        int pending = (int)parts[0];
        if (pending == -1) throw new InvalidDataException("Unsupported Flywheel Librarian format.");
        if (pending == -2) throw new InvalidDataException("Required dispatch metadata is missing or inconsistent.");
        if (pending == 0) return (0, null, [], null);
        var revisions = (string?[])parts[2]!;
        int ordered = (int)parts[1];
        if (parts.Length == 6)
        {
            _expectedHead = (string?)parts[3];
            return (pending, true, revisions, [(string)parts[4]!]);
        }
        string[]? head = null;
        if (ordered == 1)
        {
            string[] ids = (string[])parts[4]!;
            int count = Math.Min(depth, ids.Length);
            var headKeys = new RedisKey[count + 1];
            headKeys[0] = keys[^2];
            for (int i = 0; i < count; i++) headKeys[i + 1] = documentPrefix + ids[i];
            RedisResult rows = await store.ScriptEvaluateAsync(ReadHeadScript, headKeys, [(string?)parts[3] ?? ""]).WaitAsync(token).ConfigureAwait(false);
            if (rows.IsNull) return null;
            head = (string[])rows!;
            _expectedHead = ids.Length > 1 ? ids[1] : null;
        }
        return (pending, ordered < 0 ? null : ordered == 1, revisions, head);
    }

    private RedisKey[] CreateKeys(string[] controlIds)
    {
        RedisKey[] keys = new RedisKey[8 + controlIds.Length];
        keys[0] = _prefix + "flywheel.dispatch:ids";
        keys[1] = _prefix + "flywheel.jobs:ids";
        keys[2] = _prefix + "flywheel.jobs:schema";
        keys[3] = _prefix + "flywheel.jobs:index:value.state";
        keys[4] = _prefix + "flywheel.dispatch:schema";
        keys[5] = _prefix + "flywheel.dispatch:index:value.order";
        for (int i = 0; i < controlIds.Length; i++)
            keys[i + 6] = ControlKey(controlIds[i]);
        keys[^2] = _prefix + "flywheel.dispatch:version";
        keys[^1] = keys[^2]; // Same-slot placeholder until there is a head hint.
        return keys;
    }

    private const string ReadDocumentsScript = """
        local result = {}
        local i = 1
        while i <= #KEYS do
            local j = i
            while j < #KEYS and j-i < 63 and KEYS[j+1] == KEYS[i] do j = j+1 end
            if j == i then result[i] = redis.call('HGET', KEYS[i], ARGV[i])
            else
                local values = redis.call('HMGET', KEYS[i], unpack(ARGV, i, j))
                for k = i, j do result[k] = values[k-i+1] end
            end
            i = j+1
        end
        return result
        """;

    internal async ValueTask<string?[]> Documents(string[] containers, string[] ids, CancellationToken token)
    {
        var keys = new RedisKey[ids.Length];
        var fields = new RedisValue[ids.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            if (containers[i] == "flywheel.control")
            {
                keys[i] = ControlKey(ids[i]);
                fields[i] = ControlField(ids[i]);
                continue;
            }
            fields[i] = "json";
            keys[i] = _prefix + RedisIndexValue.KeySegment(containers[i]) + ":document:" + RedisIndexValue.KeySegment(ids[i].ToUpperInvariant());
        }
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (string?[])(await store.ScriptEvaluateAsync(ReadDocumentsScript, keys, fields).WaitAsync(token).ConfigureAwait(false))!;
    }

    private static RedisValue[] CreateBounds()
    {
        string state = RedisIndexValue.Encode(JobState.Scheduled.Value);
        // DispatchCandidate.Order starts with a 20-digit unsigned rank. Earlier priorities start with 2.
        return ["[" + state + "!", "[" + state + "!~", "[" + RedisIndexValue.Encode("0") + "!", "[" + RedisIndexValue.Encode("2") + "!~"];
    }
}
