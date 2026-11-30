using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader
{
    // A bucket smaller than its cap cannot block a worker, even if some leases have expired.
    // If expiry makes the result ambiguous, let Librarian evaluate the exact intersection.
    private const string LimitsScript = """
        local total = redis.call('SCARD', KEYS[1])
        if total == 0 then return 0 end
        local active
        local function blocked(path, bucket, cap)
            if cap == 0 then return 0 end
            if redis.call('SISMEMBER', KEYS[2], path) == 0 then return -1 end
            if redis.call('SCARD', bucket) < cap then return 0 end
            if active == nil then
                if redis.call('SISMEMBER', KEYS[2], 'value.leaseUntil') == 0 then return -1 end
                active = redis.call('ZLEXCOUNT', KEYS[3], ARGV[3], '+')
            end
            if active < cap then return 0 end
            if active == total then return 1 end
            return -1
        end
        local method = blocked('value.name', KEYS[4], tonumber(ARGV[1]))
        if method ~= 0 then return method end
        local partition = blocked('value.partitionId', KEYS[#KEYS], tonumber(ARGV[2]))
        return partition == 1 and 2 or partition
        """;

    internal async ValueTask<(bool Method, bool Partition)?> Limits(string method, int? methodLimit, string? partition, int? partitionLimit,
        long now, CancellationToken token)
    {
        if (methodLimit is <= 0 || partitionLimit is <= 0) return null;
        string prefix = _prefix + "flywheel.running:";
        RedisKey[] keys = new RedisKey[partitionLimit.HasValue ? 5 : 4];
        keys[0] = prefix + "ids";
        keys[1] = prefix + "schema";
        keys[2] = prefix + "index:value.leaseUntil";
        keys[3] = prefix + "bucket:value.name:" + RedisIndexValue.Encode(method);
        if (partitionLimit.HasValue) keys[4] = prefix + "bucket:value.partitionId:" + RedisIndexValue.Encode(partition);
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        int flags = (int)await store.ScriptEvaluateAsync(LimitsScript, keys,
            [methodLimit ?? 0, partitionLimit ?? 0, "(" + RedisIndexValue.Encode(now) + "!~"]).WaitAsync(token).ConfigureAwait(false);
        return flags < 0 ? null : (flags == 1, flags == 2);
    }
}
