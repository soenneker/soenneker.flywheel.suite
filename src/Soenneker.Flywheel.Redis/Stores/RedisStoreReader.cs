using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader(string storageNamespace, string keyPrefix, Func<CancellationToken, ValueTask<IDatabase>> database)
{
    // Each key belongs to the same Librarian namespace slot. This script only reads
    // Librarian's format 4/5 layout. Librarian still owns index creation and all writes.
    private const string PrimaryTime = """
        local function primaryTime()
            local now = redis.pcall('TIME')
            if now.err then return false end
            return tonumber(now[1])*1000 + math.floor(tonumber(now[2])/1000)
        end
        """;

    // Fetch a familiar, due, unpartitioned head in the same read as its dispatch row.
    // The consumer verifies all three addresses and applies the usual policy and write guards.
    private const string ClaimRows = """
        local function claimRows(row, method, now, control, k)
            if not now or not method or method == "" then return false end
            local ok, entry = pcall(cjson.decode, row)
            if not ok or type(entry) ~= "table" or type(entry.value) ~= "table" then return false end
            local v = entry.value
            if v.name ~= method or type(v.dueAt) ~= "number" or v.dueAt > now or
                v.partitionId or v.targetNodeId or v.applicationVersion then return false end
            local id = entry.key
            if type(id) ~= "string" or #id ~= 32 or not string.match(id, "^%x+$") then return false end
            -- Only the low four bits of the FNV hash select the feed shard.
            -- Garnet can stringify a numeric shard as 12.0. Feed fields always use integer suffixes.
            local shard = 5
            for i = 1, #id do shard = bit.band(bit.bxor(shard, string.byte(id, i)) * 3, 15) end
            return {shard, {redis.call("HGET", KEYS[k], "json"), redis.call("HGET", KEYS[k+1], "json"),
                redis.call("HGET", KEYS[k+2], "json"), redis.call("HGET", control, string.format("FEED-%d", shard)),
                redis.call("HGET", KEYS[k+3], "json")}}
        end
        """;

    private const string Script = PrimaryTime + "\n" + ClaimRows + "\n" + $$"""
        -- All supported writes, clears and index builds change the container version
        -- atomically. An empty-queue proof survives only while both versions match.
        if ARGV[6] ~= '-' then
            local versions = redis.call('MGET', KEYS[8], KEYS[9])
            if (versions[1] or '') == ARGV[6] and (versions[2] or '') == ARGV[7] then
                local format = redis.call('HGET', KEYS[7], '{{FormatField}}')
                if format and format ~= '4' and format ~= '5' then return {-1} end
                return {0}
            end
        end
        local function emptyQueue()
            local versions = redis.call('MGET', KEYS[8], KEYS[9])
            return {0, versions[1], versions[2]}
        end
        local pending = redis.call('SCARD', KEYS[1])
        local revisions, format
        if pending > 0 then
            revisions = redis.call('HMGET', KEYS[7], unpack(ARGV, 9))
            format = revisions[1]
        else
            format = redis.call('HGET', KEYS[7], '{{FormatField}}')
        end
        if format and format ~= '4' and format ~= '5' then return {-1} end
        -- Librarian installs populated indexes and their schema markers atomically.
        -- An empty range is ambiguous, so check its schema before using the count.
        if pending == 0 then
            if redis.call('SISMEMBER', KEYS[3], 'value.state') == 0 then
                if redis.call('SCARD', KEYS[2]) == 0 then return emptyQueue() end
                return false
            end
            if redis.call('ZLEXCOUNT', KEYS[4], ARGV[1], ARGV[2]) ~= 0 then return {-2} end
            return emptyQueue()
        end
        local scheduled = redis.call('ZLEXCOUNT', KEYS[4], ARGV[1], ARGV[2])
        if scheduled ~= pending then
            if scheduled == 0 and redis.call('SISMEMBER', KEYS[3], 'value.state') == 0 then return false end
            return {-2}
        end
        local ranked = redis.call('ZLEXCOUNT', KEYS[6], ARGV[3], ARGV[4])
        local ordered = 1
        if ranked ~= pending then
            ordered = 0
            if ranked == 0 and redis.call('SISMEMBER', KEYS[5], 'value.order') == 0 then ordered = -1 end
        end
        if ordered ~= 1 then return {pending, ordered, revisions} end
        local members = redis.call('ZRANGEBYLEX', KEYS[6], ARGV[3], ARGV[4], 'LIMIT', 0, #KEYS == 14 and 2 or 16)
        local function id(member) return string.sub(member, string.find(member, '!', 1, true) + 1) end
        -- The prior second member is a key hint only. Recheck the live ordering
        -- and read the current document in this same snapshot before using it.
        if members[1] and ARGV[5] .. id(members[1]) == KEYS[10] then
            local row = redis.call('HGET', KEYS[10], 'json')
            if row then
                local now = primaryTime()
                return {pending, ordered, revisions, members[2] and id(members[2]) or false, row, now,
                    claimRows(row, ARGV[8], now, KEYS[7], 11)}
            end
        end
        for i, member in ipairs(members) do members[i] = id(member) end
        return {pending, ordered, revisions, redis.call('GET', KEYS[9]), members}
        """;

    private const string ReadHeadScript = PrimaryTime + "\n" + ClaimRows + "\n" + """
        if (redis.call('GET', KEYS[1]) or '') ~= ARGV[1] then return {} end
        local rows = {}
        local last = ARGV[2] and 2 or #KEYS
        for i = 2, last do
            rows[i-1] = redis.call('HGET', KEYS[i], 'json')
            if rows[i-1] == false then return false end
        end
        local now = primaryTime()
        return {rows, now, claimRows(rows[1], ARGV[2], now, KEYS[3], 4)}
        """;

    private static readonly RedisValue[] Bounds = CreateBounds();
    private RedisValue[]? _claimArgs;
    private RedisValue[]? _methodArgs;
    private volatile RedisValue[]? _emptyClaimArgs;
    private string? _dispatchDocuments;
    private volatile string? _expectedHead;
    private volatile string? _lastScheduled;
    internal void RememberScheduled(string documentId) => _lastScheduled = RedisIndexValue.KeySegment(documentId.ToUpperInvariant());
    private volatile int _headDepth = 16;
    internal void SetHeadDepth(int depth) => _headDepth = depth;
    private RedisKey[]? _keys;

    private readonly string _prefix = RedisIndexValue.KeySegment(FlywheelRedisOptions.StoragePrefix(keyPrefix)) + ":{" + RedisIndexValue.KeySegment(storageNamespace) + "}:containers:";
    private readonly Lazy<RedisLibrarianDatabase> _source = new(() => new(storageNamespace, database, FlywheelRedisOptions.StoragePrefix(keyPrefix))
    {
        UseCompactStorage = true
    });
    internal RedisLibrarianDatabase Database => _source.Value;
    internal bool ReadsFrom(RedisLibrarianDatabase source) => _source.IsValueCreated && ReferenceEquals(_source.Value, source);

    internal async ValueTask<(int Pending, bool? Ordered, string?[] Revisions, string[]? Head, long? Timestamp)?> Read(string[] controlIds, CancellationToken token,
        string? method, string? policy, Action<string, string, string, string?[]> seed, int retries = 3)
    {
        RedisKey[] template = _keys ??= CreateKeys();
        string documentPrefix = _dispatchDocuments ??= _prefix + "flywheel.dispatch:document:";
        RedisKey[] keys = template;
        int depth = _headDepth;
        string? expected = depth == 1 ? _expectedHead ?? _lastScheduled : null;
        bool prefetch = depth == 1 && policy is not null && method is not null;
        var args = _emptyClaimArgs ?? (_claimArgs ??= [.. Bounds, documentPrefix, "-", "", "", .. controlIds.Select(ControlField)]);
        if (expected is not null)
        {
            keys = new RedisKey[prefetch ? 14 : 10];
            template.CopyTo(keys, 0);
            keys[9] = documentPrefix + expected;
            if (prefetch)
            {
                AddClaimKeys(keys, 10, expected, policy!);
                if (args == _claimArgs && _methodArgs is { } cached && cached[7] == method)
                    args = cached;
                else
                {
                    var withMethod = (RedisValue[])args.Clone();
                    withMethod[7] = method!;
                    if (args == _claimArgs) _methodArgs = withMethod;
                    args = withMethod;
                }
            }
        }
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        RedisResult response = await store.ScriptEvaluateAsync(Script, keys, args).WaitAsync(token).ConfigureAwait(false);
        if (response.IsNull) { _emptyClaimArgs = null; return null; }
        var parts = (RedisResult[])response!;
        int pending = (int)parts[0];
        if (pending == 0 && parts.Length == 3)
        {
            var proof = (RedisValue[])args.Clone();
            proof[5] = (string?)parts[1] ?? "";
            proof[6] = (string?)parts[2] ?? "";
            proof[7] = "";
            _expectedHead = null;
            _lastScheduled = null;
            _emptyClaimArgs = proof;
        }
        else if (pending != 0) _emptyClaimArgs = null;
        if (pending == -1) throw new InvalidDataException("Unsupported Flywheel Librarian format.");
        if (pending == -2) throw new InvalidDataException("Required dispatch metadata is missing or inconsistent.");
        if (pending == 0) return (0, null, [], null, null);
        var revisions = (string?[])parts[2]!;
        int ordered = (int)parts[1];
        if (parts.Length == 7)
        {
            if (!parts[6].IsNull) Seed(parts[6], expected!, policy!, seed);
            _expectedHead = (string?)parts[3];
            return (pending, true, revisions, [(string)parts[4]!], parts[5].IsNull ? null : (long)parts[5]);
        }
        string[]? head = null;
        if (ordered == 1)
        {
            string[] ids = (string[])parts[4]!;
            if (ids.Length == 0) return null;
            int count = Math.Min(depth, ids.Length);
            var headKeys = new RedisKey[prefetch ? 7 : count + 1];
            headKeys[0] = keys[8];
            for (int i = 0; i < count; i++) headKeys[i + 1] = documentPrefix + ids[i];
            if (prefetch)
            {
                headKeys[2] = PackedKey;
                AddClaimKeys(headKeys, 3, ids[0], policy!);
            }
            RedisValue version = (string?)parts[3] ?? "";
            RedisResult rows = await store.ScriptEvaluateAsync(ReadHeadScript, headKeys, prefetch ? [version, method!] : [version]).WaitAsync(token).ConfigureAwait(false);
            if (rows.IsNull) return null;
            var result = (RedisResult[])rows!;
            _expectedHead = ids.Length > 1 ? ids[1] : null;
            // Retry only version races. A missing row still uses the general indexed path.
            if (result.Length == 0)
                return retries > 0 ? await Read(controlIds, token, method, policy, seed, retries - 1).ConfigureAwait(false) : null;
            if (!result[2].IsNull) Seed(result[2], ids[0], policy!, seed);
            head = (string[])result[0]!;
            return (pending, true, revisions, head, result[1].IsNull ? null : (long)result[1]);
        }
        return (pending, ordered < 0 ? null : ordered == 1, revisions, head, null);
    }

    private volatile Tuple<string, RedisKey>? _lastPolicyKey;

    private void AddClaimKeys(RedisKey[] keys, int offset, string normalized, string policy)
    {
        keys[offset] = _prefix + "flywheel.jobs:document:" + normalized;
        keys[offset + 1] = _prefix + "flywheel.running:document:" + normalized;
        keys[offset + 2] = _prefix + "flywheel.payloads:document:" + normalized;
        var cached = _lastPolicyKey;
        if (cached is null || cached.Item1 != policy)
        {
            RedisKey key = _prefix + "flywheel.policies:document:" + RedisIndexValue.KeySegment(policy.ToUpperInvariant());
            _lastPolicyKey = cached = Tuple.Create(policy, key);
        }
        keys[offset + 3] = cached.Item2;
    }

    private static void Seed(RedisResult result, string id, string policy, Action<string, string, string, string?[]> seed)
    {
        var values = (RedisResult[])result!;
        seed(id, "feed-" + (int)values[0], policy, (string?[])values[1]!);
    }

    private RedisKey[] CreateKeys()
    {
        RedisKey[] keys = new RedisKey[10];
        keys[0] = _prefix + "flywheel.dispatch:ids";
        keys[1] = _prefix + "flywheel.jobs:ids";
        keys[2] = _prefix + "flywheel.jobs:schema";
        keys[3] = _prefix + "flywheel.jobs:index:value.state";
        keys[4] = _prefix + "flywheel.dispatch:schema";
        keys[5] = _prefix + "flywheel.dispatch:index:value.order";
        keys[6] = PackedKey;
        keys[7] = _prefix + "flywheel.jobs:version";
        keys[^2] = _prefix + "flywheel.dispatch:version";
        keys[^1] = keys[^2]; // Same-slot placeholder until there is a head hint.
        return keys;
    }

    private const string ReadDocumentFields = """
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
        """;

    // The fourth document is the feed field in the packed control hash. Reject a stale
    // selection before fetching or transferring the job, payload and method policy.
    private const string ClaimDocumentsScript = """
        local control = redis.call('HMGET', KEYS[4], 'FLYWHEEL.DISPATCH', ARGV[4])
        if control[1] ~= ARGV[#ARGV] then return false end
        local result = {}
        for i = 1, #KEYS do
            if i == 4 then result[i] = control[2]
            else result[i] = redis.call('HGET', KEYS[i], ARGV[i]) end
        end
        return result
        """;

    internal async ValueTask<string?[]?> ClaimDocuments(string[] containers, string[] ids, string? dispatchRevision, CancellationToken token)
    {
        if (dispatchRevision is null) return await Documents(containers, ids, token).ConfigureAwait(false);
        var result = await ReadDocumentFieldsAsync(ClaimDocumentsScript, containers, ids, token, dispatchRevision).ConfigureAwait(false);
        return result.IsNull ? null : (string?[])result!;
    }

    // A renewal always needs the same three fields. Keep the primary clock and both
    // ownership rows in one snapshot without building a general document request.
    private const string RenewalScript = PrimaryTime + "\n" + $$"""
        return {primaryTime(), {redis.call('HGET', KEYS[1], '{{FormatField}}'),
            redis.call('HGET', KEYS[2], 'json'), redis.call('HGET', KEYS[3], 'json')} }
        """;

    // Only cache immutable key names. Collisions replace an entry without affecting
    // in-flight reads, which always fetch the format, ownership and primary clock.
    private readonly Tuple<string, RedisKey[]>?[] _renewalKeys = new Tuple<string, RedisKey[]>?[64];

    private RedisKey[] RenewalKeys(string id)
    {
        int slot = StringComparer.Ordinal.GetHashCode(id) & (_renewalKeys.Length - 1);
        var cached = Volatile.Read(ref _renewalKeys[slot]);
        if (cached is not null && cached.Item1 == id) return cached.Item2;

        string key = RedisIndexValue.KeySegment(id.ToUpperInvariant());
        RedisKey[] keys = [PackedKey, _prefix + "flywheel.jobs:document:" + key, _prefix + "flywheel.running:document:" + key];
        Volatile.Write(ref _renewalKeys[slot], Tuple.Create(id, keys));
        return keys;
    }

    internal async ValueTask<(string?[] Values, long? Timestamp)> Renewal(string id, CancellationToken token)
    {
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var result = (RedisResult[])(await store.ScriptEvaluateAsync(RenewalScript, RenewalKeys(id), flags: CommandFlags.DemandMaster)
            .WaitAsync(token).ConfigureAwait(false))!;
        return ((string?[])result[1]!, result[0].IsNull ? null : (long)result[0]);
    }

    private const string ReadDocumentsScript = ReadDocumentFields + "\nreturn result";
    private const string ReadTimedDocumentsScript = PrimaryTime + "\n" + ReadDocumentFields + "\nreturn {primaryTime(), result}";

    internal async ValueTask<string?[]> Documents(string[] containers, string[] ids, CancellationToken token) =>
        (string?[])(await ReadDocumentFieldsAsync(ReadDocumentsScript, containers, ids, token).ConfigureAwait(false))!;

    internal async ValueTask<(string?[] Values, long? Timestamp)> TimedDocuments(string[] containers, string[] ids, CancellationToken token)
    {
        var result = (RedisResult[])(await ReadDocumentFieldsAsync(ReadTimedDocumentsScript, containers, ids, token).ConfigureAwait(false))!;
        return ((string?[])result[1]!, result[0].IsNull ? null : (long)result[0]);
    }

    private async ValueTask<RedisResult> ReadDocumentFieldsAsync(string script, string[] containers, string[] ids, CancellationToken token,
        string? dispatchRevision = null)
    {
        var keys = new RedisKey[ids.Length];
        var fields = new RedisValue[dispatchRevision is null ? ids.Length : ids.Length + 1];
        if (dispatchRevision is not null) fields[^1] = dispatchRevision;
        for (int i = 0; i < keys.Length; i++)
        {
            if (containers[i] == "flywheel.control")
            {
                keys[i] = PackedKey;
                fields[i] = ControlField(ids[i]);
                continue;
            }
            fields[i] = "json";
            keys[i] = _prefix + RedisIndexValue.KeySegment(containers[i]) + ":document:" + RedisIndexValue.KeySegment(ids[i].ToUpperInvariant());
        }
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await store.ScriptEvaluateAsync(script, keys, fields, CommandFlags.DemandMaster).WaitAsync(token).ConfigureAwait(false);
    }

    private static RedisValue[] CreateBounds()
    {
        string state = RedisIndexValue.Encode(JobState.Scheduled.Value);
        // DispatchCandidate.Order starts with a 20-digit unsigned rank. Earlier priorities start with 2.
        return ["[" + state + "!", "[" + state + "!~", "[" + RedisIndexValue.Encode("0") + "!", "[" + RedisIndexValue.Encode("2") + "!~"];
    }
}
