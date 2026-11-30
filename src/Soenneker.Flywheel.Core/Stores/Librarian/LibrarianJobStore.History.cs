using Soenneker.Extensions.ValueTask;
using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Communication.Responses;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore
{
    private LibrarianTable<long, JobHistoryPoint> _history => Session.History;
    private LibrarianTable<long, JobHistoryPoint> _live => Session.Live;
    private LibrarianTable<long, Sample> _samples => Session.Samples;
    private LibrarianTable<string, IdleSample> _idle => Session.Idle;


    private static JobHistoryPoint Increment(JobHistoryPoint point, JobState state) => state.Value switch
    {
        0 => point with { Scheduled = point.Scheduled + 1 },
        1 => point with { Running = point.Running + 1 },
        2 => point with { Succeeded = point.Succeeded + 1 },
        3 => point with { DeadLettered = point.DeadLettered + 1 },
        4 => point with { Cancelled = point.Cancelled + 1 },
        5 => point with { Waiting = point.Waiting + 1 },
        _ => point
    };

    private static int Shard(string id)
    {
        uint hash = 2166136261;
        foreach (char ch in id) hash = unchecked((hash ^ ch) * 16777619);
        return (int)(hash & 15);
    }

    private static Dictionary<long, JobHistoryPoint> CombineHistory(IReadOnlyList<LibrarianEntry<long, JobHistoryPoint>> entries, Dictionary<long, JobHistoryPoint>? result = null)
    {
        result ??= new Dictionary<long, JobHistoryPoint>();
        foreach (var entry in entries)
        {
            JobHistoryPoint point = entry.Value;
            if (result.TryGetValue(point.Timestamp, out var previous))
                point = point with { Scheduled = point.Scheduled + previous.Scheduled, Running = point.Running + previous.Running,
                    Succeeded = point.Succeeded + previous.Succeeded, Cancelled = point.Cancelled + previous.Cancelled,
                    Waiting = point.Waiting + previous.Waiting, DeadLettered = point.DeadLettered + previous.DeadLettered };
            result[point.Timestamp] = point;
        }
        return result;
    }

    protected virtual bool UsesAtomicCounters => false;

    protected virtual ValueTask<bool> ReadAtomicCounters(bool live, long first, long last, Dictionary<long, JobHistoryPoint> points, CancellationToken token) =>
        new(true);

    private async ValueTask<Dictionary<long, JobHistoryPoint>> ReadHistoryBuckets(bool live, long first, long last, long now)
    {
        var table = live ? _live : _history;
        if (!UsesAtomicCounters)
            return CombineHistory(await table.Range("key", first, last + 15));
        var points = new Dictionary<long, JobHistoryPoint>();
        table.TrackScan();
        long oldest = live ? first : (HistoryThrough(now) / 300000 + 1) * 300000;
        bool hasDocuments = await ReadAtomicCounters(live, Math.Max(first, oldest), last, points, Session.Token);
        if (hasDocuments) CombineHistory(await table.Range("key", first, last + 15), points);
        return points;
    }

    private async Task RecordTransition(JobState state, long now, string id)
    {
        if (UsesAtomicCounters)
        {
            (Session.CounterIncrements ??= []).Add((now, state.Value));
            return;
        }
        int shard = Shard(id);
        long bucket = now / 300000 * 300000;
        await _history.Set(bucket + shard, Increment((await _history.Get(bucket + shard)) ?? new JobHistoryPoint(bucket, 0, 0, 0, 0), state)).NoSync();
        long second = now / 1000 * 1000;
        await _live.Set(second + shard, Increment((await _live.Get(second + shard)) ?? new JobHistoryPoint(second, 0, 0, 0, 0), state)).NoSync();
    }

    private async Task PruneLive(long now, int take = 128, bool live = true, bool samples = true)
    {
        long through = LiveThrough(now);
        if (live)
        {
            foreach (var entry in await _live.Range("key", maximum: through, take: take)) await _live.Remove(entry.Key).NoSync();
        }
        if (samples)
        {
            foreach (var entry in await _samples.Range("key", maximum: through, take: take)) await _samples.Remove(entry.Key).NoSync();
        }
    }

    public Task<bool> SampleLiveActivity(CancellationToken cancellationToken)
    {
        return Mutate(cancellationToken, async now =>
        {
            var snapshot = Session.Activity;
            await PruneLive(now, live: snapshot?.PruneLive ?? true, samples: snapshot?.PruneSamples ?? true);
            long running = snapshot?.Running ?? await _jobs.Count("state", JobState.Running.Value);
            long pending = snapshot?.Pending ?? await _jobs.Count("state", JobState.Scheduled.Value);
            long queued = snapshot?.Queued ?? await _jobs.CountRange("scheduledOrder", minimum: "", maximum: ScheduledUpperBound(now));
            long scheduled = pending - queued;
            await _samples.Set(now / 1000 * 1000, new Sample(scheduled, running, queued)).NoSync();
            bool active = scheduled + running + queued != 0;
            if (!active) await _idle.Set("latest", new IdleSample(now / 1000 * 1000, Session.LifecycleRevision)).NoSync();
            else await _idle.Remove("latest").NoSync();
            return active;
        }, controlIds: _sampleControlIds);
    }

    public Task<IReadOnlyList<JobHistoryPoint>> GetLiveActivity(CancellationToken cancellationToken = default) =>
        ReadSnapshot<IReadOnlyList<JobHistoryPoint>>(cancellationToken, async now =>
        {
            var result = new List<JobHistoryPoint>(61);
            long last = now / 1000 * 1000;
            var points = await ReadHistoryBuckets(true, last - 60000, last, now);
            var samples = (await _samples.Range("key", last - 60000, last)).ToDictionary(p => p.Key, p => p.Value);
            IdleSample? idle = await _idle.Get("latest");
            for (long stamp = last - 60000; stamp <= last; stamp += 1000)
            {
                JobHistoryPoint point = points.GetValueOrDefault(stamp) ?? new JobHistoryPoint(stamp, 0, 0, 0, 0);
                if (samples.TryGetValue(stamp, out Sample sample))
                    point = point with { ScheduledCount = sample.Scheduled, RunningCount = sample.Running, QueuedCount = sample.Queued };
                else if (idle is not null && idle.Revision == Session.LifecycleRevision && stamp >= idle.Timestamp)
                    point = point with { ScheduledCount = 0, RunningCount = 0, QueuedCount = 0 };
                result.Add(point);
            }
            return result;
        }, controlIds: LiveControls);

    public Task<IReadOnlyList<JobHistoryPoint>> GetHistory(DateTimeOffset startAt, DateTimeOffset endAt,
        CancellationToken cancellationToken = default) =>
        ReadHistory(startAt.ToUnixTimeMilliseconds(), endAt.ToUnixTimeMilliseconds(), cancellationToken);

    public Task<IReadOnlyList<JobHistoryPoint>> GetHistory(CancellationToken cancellationToken = default) =>
        ReadHistory(null, null, cancellationToken);

    private Task<IReadOnlyList<JobHistoryPoint>> ReadHistory(long? startAt, long? endAt, CancellationToken cancellationToken) =>
        ReadSnapshot<IReadOnlyList<JobHistoryPoint>>(cancellationToken, async now =>
        {
            long end = endAt ?? now;
            long start = startAt ?? end - (long)Math.Min(HistoryRetention.TotalMilliseconds, TimeSpan.FromDays(1).TotalMilliseconds);
            if (start >= end || end > now + 300000 || start < end - HistoryRetention.TotalMilliseconds)
                throw new ArgumentOutOfRangeException(nameof(startAt));
            var points = await ReadHistoryBuckets(false, start / 300000 * 300000, (end - 1) / 300000 * 300000, now);
            var result = new List<JobHistoryPoint>(checked((int)((end - 1) / 300000 - start / 300000 + 1)));
            for (long stamp = start / 300000 * 300000; stamp <= (end - 1) / 300000 * 300000; stamp += 300000)
                result.Add(points.GetValueOrDefault(stamp) ?? new JobHistoryPoint(stamp, 0, 0, 0, 0));
            return result;
        }, controlIds: HistoryControls, operation: nameof(GetHistory));
}
