using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader
{
    // Read only. The regular maintenance transactions recheck each candidate before mutating it.
    // If a nonempty container lacks its index (including after an upgrade), run the regular phase to build it.
    private const string MaintenanceScript = """
        local format = redis.call('HGET', KEYS[1], 'json')
        if format and format ~= '4' and format ~= '5' then return -1 end
        local sets = {KEYS[2], KEYS[3], KEYS[4]}
        for k = 5, #KEYS, 3 do sets[#sets+1] = KEYS[k] end
        if redis.call('EXISTS', unpack(sets)) == 0 then return -2 end
        if #ARGV == 0 then return 7 end
        local due = {false, false, false}
        due[3] = redis.call('EXISTS', KEYS[2], KEYS[3], KEYS[4]) > 0
        for i = 1, #ARGV, 4 do
            local phase = tonumber(ARGV[i])
            local k = 5 + (i - 1) / 4 * 3
            if not due[phase] and redis.call('EXISTS', KEYS[k]) == 1 then
                due[phase] = redis.call('SISMEMBER', KEYS[k+1], ARGV[i+1]) == 0 or
                    redis.call('ZLEXCOUNT', KEYS[k+2], ARGV[i+2], ARGV[i+3]) > 0
            end
        end
        return (due[1] and 1 or 0) + (due[2] and 2 or 0) + (due[3] and 4 or 0)
        """;

    private static readonly (string Table, string Path, int Phase)[] MaintenanceRanges =
    [
        ("running", "value.leaseUntil", 1), ("schedules", "value.dueAt", 2),
        ("instanceChecks", "value", 3), ("jobs", "value.targetNodeId", 3), ("jobs", "completedAt", 3),
        ("history", "key", 3), ("logs", "value.expiresAt", 3), ("dispatch", "value.name", 3),
        ("rates", "value.until", 3), ("live", "key", 3), ("samples", "key", 3), ("nodes", "value.expiresAt", 3)
    ];

    private static readonly string NumberMinimum = "[" + RedisIndexValue.Encode(long.MinValue) + "!";
    private static readonly string StringMinimum = "[" + RedisIndexValue.Encode("") + "!";
    private static readonly string Exporter = RedisIndexValue.Encode("Flywheel.LogArchive.Export");
    private RedisKey[]? _maintenanceKeys;

    private bool _lastMaintenanceWasEmpty;

    internal async ValueTask<bool> IsMaintenanceEmpty(CancellationToken token)
    {
        if (!_lastMaintenanceWasEmpty || _maintenanceKeys is not { } keys) return false;
        // Revalidate on Redis every time. Only an empty namespace can skip reading server time.
        return await MaintenanceFlags(keys, [], token).ConfigureAwait(false) == -2;
    }

    private async ValueTask<int> MaintenanceFlags(RedisKey[] keys, RedisValue[] args, CancellationToken token)
    {
        IDatabase store = await database(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        int flags = (int)await store.ScriptEvaluateAsync(MaintenanceScript, keys, args).WaitAsync(token).ConfigureAwait(false);
        if (flags == -1) throw new InvalidDataException("Unsupported Flywheel Librarian format.");
        _lastMaintenanceWasEmpty = flags == -2;
        return flags;
    }

    internal async ValueTask<(bool Recovery, bool Schedules, bool Prune)> Maintenance(long now, long completedThrough,
        long historyThrough, long liveThrough, long nodesThrough, string instanceOffsetId, string retentionOffsetId,
        string retiredScheduleId, CancellationToken token)
    {
        var keys = _maintenanceKeys ??= MaintenanceKeys(instanceOffsetId, retentionOffsetId, retiredScheduleId);
        string current = Upper(now), live = Upper(liveThrough);
        var args = new RedisValue[MaintenanceRanges.Length * 4];
        for (int i = 0; i < MaintenanceRanges.Length; i++)
        {
            var (table, path, phase) = MaintenanceRanges[i];
            int p = i * 4;
            args[p] = phase;
            args[p + 1] = path;
            args[p + 2] = path switch
            {
                "value.targetNodeId" => StringMinimum,
                "value.name" => "[" + Exporter + "!",
                "key" => "-",
                _ => NumberMinimum
            };
            args[p + 3] = (table, path) switch
            {
                (_, "value.targetNodeId") => "+",
                (_, "completedAt") => Upper(completedThrough),
                ("history", _) => Upper(historyThrough),
                ("dispatch", _) => "[" + Exporter + "!~",
                ("live" or "samples", _) => live,
                ("nodes", _) => Upper(nodesThrough),
                _ => current
            };
        }
        int flags = await MaintenanceFlags(keys, args, token).ConfigureAwait(false);
        if (flags == -2) return default;
        return ((flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0);
    }

    private static string Upper(long value) => "[" + RedisIndexValue.Encode(value) + "!~";

    private RedisKey[] MaintenanceKeys(string instanceOffsetId, string retentionOffsetId, string retiredScheduleId)
    {
        var keys = new RedisKey[4 + MaintenanceRanges.Length * 3];
        keys[0] = _prefix + "flywheel.control:document:FORMAT";
        keys[1] = _prefix + "flywheel.metadata:document:" + instanceOffsetId.ToUpperInvariant();
        keys[2] = _prefix + "flywheel.metadata:document:" + retentionOffsetId.ToUpperInvariant();
        keys[3] = _prefix + "flywheel.schedules:document:" + retiredScheduleId.ToUpperInvariant();
        for (int i = 0; i < MaintenanceRanges.Length; i++)
        {
            var (table, path, _) = MaintenanceRanges[i];
            string prefix = _prefix + "flywheel." + table + ":";
            int k = 4 + i * 3;
            keys[k] = prefix + "ids";
            keys[k + 1] = prefix + "schema";
            keys[k + 2] = prefix + "index:" + path;
        }
        return keys;
    }
}
