using System.Buffers.Binary;
using System.Globalization;
using Soenneker.Flywheel.Communication.Responses;
using Soenneker.Librarian.Abstractions.Transactions;
using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader
{
    private static string CounterName(bool live, long stamp) => string.Create(CultureInfo.InvariantCulture, $"{(live ? "live-" : "history-")}{stamp}");

    internal ValueTask<bool> CommitCounters(LibrarianBatch batch, IReadOnlyList<(long Timestamp, int State)> increments,
        TimeSpan retention, CancellationToken token)
    {
        var counters = new RedisCounterIncrement[increments.Count * 2];
        long previousMinute = -1, previousHour = -1;
        string liveName = "", historyName = "";
        for (int i = 0; i < increments.Count; i++)
        {
            var (now, state) = increments[i];
            long second = now / 1000 * 1000;
            long bucket = now / 300000 * 300000;
            long minute = second / 60000 * 60000;
            long hour = bucket / 3600000 * 3600000;
            if (minute != previousMinute)
            {
                liveName = CounterName(true, minute);
                previousMinute = minute;
            }
            if (hour != previousHour)
            {
                historyName = CounterName(false, hour);
                previousHour = hour;
            }
            counters[2 * i] = new(liveName, SlotIndex(second, minute, 1000) + state, 1, minute + 120000);
            counters[2 * i + 1] = new(historyName, SlotIndex(bucket, hour, 300000) + state, 1,
                hour + 3600000 + (long)retention.TotalMilliseconds);
        }
        return Database.ExecuteCounterBatch(batch, "flywheel.control", counters, token);
    }

    internal async ValueTask<bool> ReadCounters(bool live, long first, long last, Dictionary<long, JobHistoryPoint> points, CancellationToken token)
    {
        IDatabase store = await database(token).ConfigureAwait(false);
        long interval = live ? 1000 : 300000;
        long pageSize = live ? 60000 : 3600000;
        string table = live ? "live" : "history";
        RedisKey documentIds = _prefix + "flywheel." + table + ":ids";
        first = Math.Max(0, first);
        if (first > last) return await store.KeyExistsAsync(documentIds).WaitAsync(token).ConfigureAwait(false);
        long page = first / pageSize * pageSize;
        bool hasDocuments = false;
        while (page <= last)
        {
            int count = (int)Math.Min(128L, (last - page) / pageSize + 1);
            var keys = new RedisKey[count + 1];
            keys[0] = documentIds;
            for (int i = 0; i < count; i++)
                keys[i + 1] = Database.GetCounterKey(CounterName(live, page + i * pageSize));
            var response = (RedisResult[])(await store.ScriptEvaluateAsync(ReadCounterPages, keys)
                .WaitAsync(token).ConfigureAwait(false))!;
            hasDocuments |= (long)response[0] != 0;
            var rows = (RedisResult[])response[1]!;
            for (int i = 0; i < count; i++, page += pageSize)
            {
                if (rows[i].IsNull) continue;
                byte[] bytes = (byte[])rows[i]!;
                if (bytes.Length > 24 * (pageSize / interval) || bytes.Length % 4 != 0)
                    throw new InvalidDataException("Invalid Flywheel transition counters.");
                for (long stamp = Math.Max(first, page); stamp <= last && stamp < page + pageSize; stamp += interval)
                {
                    int slot = SlotIndex(stamp, page, interval);
                    if (slot * 4 >= bytes.Length) break;
                    points.Add(stamp, new JobHistoryPoint(stamp, Slot(bytes, slot), Slot(bytes, slot + 1), Slot(bytes, slot + 2),
                        Slot(bytes, slot + 3), Slot(bytes, slot + 4), Slot(bytes, slot + 5)));
                }
            }
        }
        return hasDocuments;
    }

    private const string ReadCounterPages = """
        return {redis.call('EXISTS', KEYS[1]), redis.call('MGET', unpack(KEYS, 2))}
        """;

    private static int SlotIndex(long stamp, long page, long interval) => (int)((stamp - page) / interval) * 6;

    private static int Slot(byte[] bytes, int index) => index * 4 < bytes.Length
        ? BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(index * 4)) : 0;
}
