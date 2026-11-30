using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Core.Stores.Librarian;
using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader
{
    private const string CountScript = """
        local format = redis.call('HGET', KEYS[1], 'json')
        if format and format ~= '4' and format ~= '5' then return -2 end
        if #KEYS == 2 then return redis.call('SCARD', KEYS[2]) end
        if redis.call('SISMEMBER', KEYS[3], ARGV[1]) == 1 then return redis.call('ZLEXCOUNT', KEYS[4], ARGV[2], ARGV[3]) end
        if redis.call('EXISTS', KEYS[2]) == 0 then return 0 end
        return -1
        """;

    internal async ValueTask<long?> Count(string container, string? path, object? minimum, object? maximum, CancellationToken token)
    {
        string prefix = _prefix + container + ":";
        RedisKey format = _prefix + "flywheel.control:document:FORMAT";
        RedisKey[] keys = path is null ? [format, prefix + "ids"] : [format, prefix + "ids", prefix + "schema", prefix + "index:" + path];
        RedisValue[] args = path is null ? [] : [path, minimum is null ? "-" : "[" + RedisIndexValue.Encode(minimum) + "!",
            maximum is null ? "+" : "[" + RedisIndexValue.Encode(maximum) + "!~"];
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        long count = (long)await store.ScriptEvaluateAsync(CountScript, keys, args).WaitAsync(token).ConfigureAwait(false);
        if (count == -2) throw new InvalidDataException("Unsupported Flywheel Librarian format.");
        return count < 0 ? null : checked((int)count);
    }

    private const string ActivityScript = """
        local format = redis.call('HGET', KEYS[1], 'json')
        if format and format ~= '4' and format ~= '5' then return {-1} end
        local pending, queued, running = 0, 0, 0
        if redis.call('EXISTS', KEYS[2]) == 1 then
            if redis.call('SISMEMBER', KEYS[3], 'value.state') == 0 or
                redis.call('SISMEMBER', KEYS[3], 'scheduledOrder') == 0 then return false end
            pending = redis.call('ZLEXCOUNT', KEYS[4], ARGV[1], ARGV[2])
            queued = redis.call('ZLEXCOUNT', KEYS[5], ARGV[5], ARGV[6])
            if #KEYS > 5 then running = redis.call('ZLEXCOUNT', KEYS[4], ARGV[3], ARGV[4]) end
        end
        if #KEYS == 5 then return {pending, queued} end
        local function prune(k)
            if redis.call('EXISTS', KEYS[k]) == 0 then return 0 end
            if redis.call('SISMEMBER', KEYS[k+1], 'key') == 0 then return 1 end
            return redis.call('ZLEXCOUNT', KEYS[k+2], '-', ARGV[7])
        end
        local revisions = {format}
        for i = 14, #KEYS do revisions[#revisions+1] = redis.call('HGET', KEYS[i], 'json') end
        return {pending, queued, running, prune(6), prune(9), redis.call('HGET', KEYS[12], 'json'),
            redis.call('HGET', KEYS[13], 'json'), revisions}
        """;

    private static readonly string RunningIndex = RedisIndexValue.Encode(JobState.Running.Value);
    private RedisKey[]? _activityKeys;

    internal async ValueTask<LibrarianActivitySnapshot?> Activity(string queuedThrough, long liveThrough, string? sampleId, string? idleId,
        string[] controls, CancellationToken token)
    {
        var fixedKeys = _activityKeys ??= [ _prefix + "flywheel.control:document:FORMAT", _prefix + "flywheel.jobs:ids",
            _prefix + "flywheel.jobs:schema", _prefix + "flywheel.jobs:index:value.state", _prefix + "flywheel.jobs:index:scheduledOrder" ];
        RedisKey[] keys = fixedKeys;
        if (sampleId is not null)
        {
            keys = new RedisKey[12 + controls.Length];
            fixedKeys.CopyTo(keys, 0);
            keys[5] = _prefix + "flywheel.live:ids";
            keys[6] = _prefix + "flywheel.live:schema";
            keys[7] = _prefix + "flywheel.live:index:key";
            keys[8] = _prefix + "flywheel.samples:ids";
            keys[9] = _prefix + "flywheel.samples:schema";
            keys[10] = _prefix + "flywheel.samples:index:key";
            keys[11] = _prefix + "flywheel.samples:document:" + sampleId.ToUpperInvariant();
            keys[12] = _prefix + "flywheel.idle:document:" + idleId!.ToUpperInvariant();
            for (int i = 1; i < controls.Length; i++) keys[12+i] = _prefix + "flywheel.control:document:" + controls[i].ToUpperInvariant();
        }
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        RedisResult reply = await store.ScriptEvaluateAsync(ActivityScript, keys,
            [Bounds[0], Bounds[1], "[" + RunningIndex + "!", "[" + RunningIndex + "!~", StringMinimum,
             "[" + RedisIndexValue.Encode(queuedThrough) + "!~", Upper(liveThrough)]).WaitAsync(token).ConfigureAwait(false);
        if (reply.IsNull) return null;
        var parts = (RedisResult[])reply!;
        long pending = (long)parts[0];
        if (pending < 0) throw new InvalidDataException("Unsupported Flywheel Librarian format.");
        if (sampleId is null) return new(pending, (long)parts[1], 0, false, false, null, null, []);
        return new(pending, (long)parts[1], (long)parts[2], (long)parts[3] > 0, (long)parts[4] > 0,
            (string?)parts[5], (string?)parts[6], (string?[])parts[7]!);
    }
}
