using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader
{
    // Only skip pruning when the node expiry index proves there is no work. An owner
    // bucket is exact if all running leases are active. Otherwise use the full query.
    private const string HeartbeatScript = """
        local prune = 1
        if redis.call('SISMEMBER', KEYS[1], 'value.expiresAt') == 1 and
            redis.call('ZLEXCOUNT', KEYS[2], ARGV[1], ARGV[2]) == 0 then prune = 0 end
        local total = redis.call('SCARD', KEYS[3])
        if total == 0 then return {prune, 0} end
        if redis.call('SISMEMBER', KEYS[4], 'value.owner') == 0 then return {prune, -1} end
        local owned = redis.call('SCARD', KEYS[5])
        if owned == 0 then return {prune, 0} end
        if redis.call('SISMEMBER', KEYS[6], 'value.leaseUntil') == 1 and
            redis.call('ZLEXCOUNT', KEYS[7], ARGV[3], '+') == total then return {prune, owned} end
        return {prune, -1}
        """;

    private volatile Tuple<string, RedisKey[]>? _heartbeatKeys;

    private RedisKey[] HeartbeatKeys(string node)
    {
        if (_heartbeatKeys is { } cached && cached.Item1 == node) return cached.Item2;
        RedisKey[] keys = [
            _prefix + "flywheel.nodes:schema", _prefix + "flywheel.nodes:index:value.expiresAt",
            _prefix + "flywheel.running:ids", _prefix + "flywheel.jobs:schema",
            _prefix + "flywheel.jobs:bucket:value.owner:" + RedisIndexValue.Encode(node),
            _prefix + "flywheel.running:schema", _prefix + "flywheel.running:index:value.leaseUntil"
        ];
        _heartbeatKeys = Tuple.Create(node, keys);
        return keys;
    }

    internal async ValueTask<(bool Prune, int? Busy)> HeartbeatSample(string node, long now, long nodesThrough, CancellationToken token)
    {
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var result = (RedisResult[])(await store.ScriptEvaluateAsync(HeartbeatScript, HeartbeatKeys(node),
            [NumberMinimum, Upper(nodesThrough), "(" + RedisIndexValue.Encode(now) + "!~"]).WaitAsync(token).ConfigureAwait(false))!;
        int busy = (int)result[1];
        return ((int)result[0] != 0, busy < 0 ? null : busy);
    }
}
