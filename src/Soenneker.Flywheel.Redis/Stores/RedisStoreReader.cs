using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader(string storageNamespace, string keyPrefix, Func<CancellationToken, ValueTask<IDatabase>> database)
{
    // Each key belongs to the same Librarian namespace slot. This script only reads
    // Librarian's format 4/5 layout. Librarian still owns index creation and all writes.
    private const string Script = """
        local format = redis.call('HGET', KEYS[8], 'json')
        if format and format ~= '4' and format ~= '5' then return {-1} end
        local pending = redis.call('SCARD', KEYS[1])
        if redis.call('SISMEMBER', KEYS[3], 'value.state') == 0 then
            if pending == 0 and redis.call('SCARD', KEYS[2]) == 0 then return {0} end
            return false
        end
        if pending ~= redis.call('ZLEXCOUNT', KEYS[4], ARGV[1], ARGV[2]) then return {-2} end
        if pending == 0 then return {0} end
        local ordered = -1
        if redis.call('SISMEMBER', KEYS[5], 'value.orderVersion') == 1 and redis.call('SISMEMBER', KEYS[5], 'value.order') == 1 then
            ordered = 0
            if redis.call('ZLEXCOUNT', KEYS[6], ARGV[3], ARGV[4]) == pending and
                redis.call('ZLEXCOUNT', KEYS[7], ARGV[5], '+') == pending then ordered = 1 end
        end
        local revisions = {format}
        for i = 9, #KEYS - 1 do revisions[#revisions + 1] = redis.call('HGET', KEYS[i], 'json') end
        if ordered ~= 1 then return {pending, ordered, revisions} end
        local members = redis.call('ZRANGEBYLEX', KEYS[7], ARGV[5], '+', 'LIMIT', 0, 16)
        for i, member in ipairs(members) do members[i] = string.sub(member, string.find(member, '!', 1, true) + 1) end
        return {pending, ordered, revisions, redis.call('GET', KEYS[#KEYS]), members}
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
    private RedisKey[]? _keys;

    private readonly string _prefix = RedisIndexValue.KeySegment(keyPrefix) + ":{" + RedisIndexValue.KeySegment(storageNamespace) + "}:containers:";
    private readonly Lazy<RedisLibrarianDatabase> _source = new(() => new(storageNamespace, database, keyPrefix));
    internal RedisLibrarianDatabase Database => _source.Value;
    internal bool ReadsFrom(RedisLibrarianDatabase source) => _source.IsValueCreated && ReferenceEquals(_source.Value, source);

    internal async ValueTask<(int Pending, bool? Ordered, string?[] Revisions, string[]? Head)?> Read(string[] controlIds, CancellationToken token)
    {
        RedisKey[] keys = _keys ??= CreateKeys(controlIds);
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        RedisResult response = await store.ScriptEvaluateAsync(Script, keys, Bounds).WaitAsync(token).ConfigureAwait(false);
        if (response.IsNull) return null;
        var parts = (RedisResult[])response!;
        int pending = (int)parts[0];
        if (pending == -1) throw new InvalidDataException("Unsupported Flywheel Librarian format.");
        if (pending == -2) throw new InvalidDataException("Required dispatch metadata is missing or inconsistent.");
        if (pending == 0) return (0, null, [], null);
        var revisions = (string?[])parts[2]!;
        int ordered = (int)parts[1];
        string[]? head = null;
        if (ordered == 1)
        {
            string[] ids = (string[])parts[4]!;
            var headKeys = new RedisKey[ids.Length + 1];
            headKeys[0] = keys[^1];
            for (int i = 0; i < ids.Length; i++) headKeys[i + 1] = _prefix + "flywheel.dispatch:document:" + ids[i];
            RedisResult rows = await store.ScriptEvaluateAsync(ReadHeadScript, headKeys, [(string?)parts[3] ?? ""]).WaitAsync(token).ConfigureAwait(false);
            if (rows.IsNull) return null;
            head = (string[])rows!;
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
        keys[5] = _prefix + "flywheel.dispatch:index:value.orderVersion";
        keys[6] = _prefix + "flywheel.dispatch:index:value.order";
        for (int i = 0; i < controlIds.Length; i++)
            keys[i + 7] = _prefix + "flywheel.control:document:" + RedisIndexValue.KeySegment(controlIds[i].ToUpperInvariant());
        keys[^1] = _prefix + "flywheel.dispatch:version";
        return keys;
    }

    private const string ReadDocumentsScript = """
        local result = {}
        for i = 1, #KEYS do result[i] = redis.call('HGET', KEYS[i], 'json') end
        return result
        """;

    internal async ValueTask<string?[]> Documents(string[] containers, string[] ids, CancellationToken token)
    {
        var keys = new RedisKey[ids.Length];
        for (int i = 0; i < keys.Length; i++)
            keys[i] = _prefix + RedisIndexValue.KeySegment(containers[i]) + ":document:" + RedisIndexValue.KeySegment(ids[i].ToUpperInvariant());
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return (string?[])(await store.ScriptEvaluateAsync(ReadDocumentsScript, keys).WaitAsync(token).ConfigureAwait(false))!;
    }

    private static RedisValue[] CreateBounds()
    {
        string state = RedisIndexValue.Encode(JobState.Scheduled.Value);
        string version = RedisIndexValue.Encode(2);
        return ["[" + state + "!", "[" + state + "!~", "[" + version + "!", "[" + version + "!~", "[" + RedisIndexValue.Encode("") + "!"];
    }
}
