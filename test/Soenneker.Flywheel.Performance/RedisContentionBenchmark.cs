using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Communication.Requests;
using Soenneker.Flywheel.Redis;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis.Performance;

public static class RedisContentionBenchmark
{
    public static async Task Run()
    {
        int jobsPerHost = int.TryParse(Environment.GetEnvironmentVariable("FLYWHEEL_BENCHMARK_JOBS_PER_HOST"), out int jobs) && jobs > 0
            ? jobs : 30;
        int hostCount = int.TryParse(Environment.GetEnvironmentVariable("FLYWHEEL_BENCHMARK_HOSTS"), out int hosts) ? hosts : 4;
        int perHost = int.TryParse(Environment.GetEnvironmentVariable("FLYWHEEL_LEASES_PER_HOST"), out int leasesPerHost) ? leasesPerHost : 1;
        if (hostCount is < 1 or > 64 || perHost is < 1 or > 256) throw new ArgumentOutOfRangeException();
        bool profile = Environment.GetEnvironmentVariable("FLYWHEEL_PROFILE_RENEWALS") == "1";
        var traces = new ConcurrentBag<RenewalTrace>();
        var active = new AsyncLocal<RenewalTrace?>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(
            Environment.GetEnvironmentVariable("FLYWHEEL_TEST_REDIS") ?? "localhost:6379");
        if (profile) connection.RegisterProfiler(() => active.Value?.Session!);
        IDatabase db = connection.GetDatabase();
        string ns = "contention-" + Guid.NewGuid().ToString();
        var stores = Enumerable.Range(0, hostCount).Select(_ => new RedisJobStore(_ => Task.FromResult(db), ns)).ToArray();
        long conflicts = 0, timeouts = 0, schemaOrVersionRetries = 0;
        var conflictsByOperation = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Soenneker.Flywheel.Storage" ||
                instrument.Meter.Name == "Soenneker.Librarian.Redis" && instrument.Name == "librarian.redis.batch.conflicts")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == "librarian.redis.batch.conflicts")
                foreach (var tag in tags)
                    if (tag.Key == "condition" && tag.Value is "schema_or_version")
                        Interlocked.Add(ref schemaOrVersionRetries, value);
            if (instrument.Name == "flywheel.storage.conflicts")
            {
                Interlocked.Add(ref conflicts, value);
                foreach (var tag in tags)
                    if (tag.Key == "operation" && tag.Value is string operation)
                        conflictsByOperation.AddOrUpdate(operation, static (_, count) => count, static (_, prior, count) => prior + count, value);
            }
            if (instrument.Name == "flywheel.storage.timeouts") Interlocked.Add(ref timeouts, value);
        });
        if (profile) listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (instrument.Name == "flywheel.storage.gate_wait" && active.Value is { } trace) trace.GateMs += value;
        });
        listener.Start();
        var renewals = new ConcurrentBag<double>();
        var operations = new ConcurrentBag<double>();
        using var backgroundStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var background = new List<Task>();
        try
        {
            var leases = new JobLease[hostCount * perHost];
            for (int i = 0; i < leases.Length; i++)
            {
                int index = i % hostCount;
                await stores[index].Enqueue(new EnqueueRequest("heartbeat", "{}", new JobPolicy(), TimeSpan.Zero), ct);
                leases[i] = await stores[index].Claim("host-" + index, TimeSpan.FromSeconds(30), ct)
                    ?? throw new InvalidOperationException("Unable to seed renewal load.");
            }
            long origin = Stopwatch.GetTimestamp();
            for (int i = 0; i < leases.Length; i++)
            {
                RedisJobStore host = stores[i % hostCount];
                JobLease lease = leases[i];
                background.Add(Loop(TimeSpan.FromMilliseconds(100), async token =>
                {
                    if (profile) active.Value = new RenewalTrace();
                    long start = Stopwatch.GetTimestamp();
                    if (await host.Renew(lease, TimeSpan.FromSeconds(30), token) != LeaseStatus.Renewed)
                        throw new InvalidOperationException("A live lease was lost under contention.");
                    double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    renewals.Add(elapsedMs);
                    if (active.Value is { } trace)
                    {
                        active.Value = null;
                        trace.Finish(origin, elapsedMs);
                        traces.Add(trace);
                    }
                }));
                if (i < hostCount && Environment.GetEnvironmentVariable("FLYWHEEL_SKIP_MAINTENANCE") != "1")
                    background.Add(Loop(TimeSpan.FromMilliseconds(500), token => host.Maintain(20, token)));
            }
            long requests = connection.OperationCount;
            long pauseTicks = GC.GetTotalPauseDuration().Ticks;
            long allocated = GC.GetTotalAllocatedBytes(true);
            long started = Stopwatch.GetTimestamp();
            await Task.WhenAll(stores.Select(async (host, index) =>
            {
                for (int i = 0; i < jobsPerHost; i++)
                {
                    long start = Stopwatch.GetTimestamp();
                    await host.Enqueue(new EnqueueRequest("work", "{}", new JobPolicy(), TimeSpan.Zero), ct);
                    JobLease lease = await host.Claim("worker-" + index, TimeSpan.FromSeconds(30), ct)
                        ?? throw new InvalidOperationException("Queued work was not claimable.");
                    if (!await host.Finish(lease, JobOutcome.Succeeded, null, TimeSpan.Zero, ct))
                        throw new InvalidOperationException("Completion lost ownership.");
                    operations.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
            }));
            double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
            pauseTicks = GC.GetTotalPauseDuration().Ticks - pauseTicks;
            allocated = GC.GetTotalAllocatedBytes(true) - allocated;
            requests = connection.OperationCount - requests;
            await backgroundStop.CancelAsync();
            await Task.WhenAll(background);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Hosts = stores.Length, LeasesPerHost = perHost, SchemaOrVersionRetries = schemaOrVersionRetries,
                RenewalsOverTwoCommands = profile ? traces.Count(t => t.Commands > 2) : (int?)null,
                MaxRenewalCommands = traces.Max(t => (int?)t.Commands),
                RenewalProfile = traces.OrderByDescending(t => t.TotalMs).Take(8), Completed = operations.Count, Seconds = elapsed,
                BytesPerJob = allocated / operations.Count, ClientOperationsPerJob = (double)requests / operations.Count,
                GcPauseMilliseconds = TimeSpan.FromTicks(pauseTicks).TotalMilliseconds, ConflictsByOperation = conflictsByOperation,
                JobsPerSecond = operations.Count / elapsed, Conflicts = conflicts, Timeouts = timeouts,
                CycleP95Milliseconds = Percentile(operations, .95), RenewalCount = renewals.Count,
                RenewalP99Milliseconds = Percentile(renewals, .99),
                RenewalP95Milliseconds = Percentile(renewals, .95), RenewalMaxMilliseconds = Percentile(renewals, 1)
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            await backgroundStop.CancelAsync();
            try { await Task.WhenAll(background); }
            finally
            {
                foreach (var store in stores) await store.DisposeAsync();
                IServer server = connection.GetServer((await db.IdentifyEndpointAsync(FlywheelRedisOptions.StoragePrefix("flywheel") + ":{" + ns + "}:containers:"))!);
                await foreach (RedisKey key in server.KeysAsync(pattern: FlywheelRedisOptions.StoragePrefix("flywheel") + ":{" + ns + "}:containers:*")) await db.KeyDeleteAsync(key);
            }
        }
        async Task Loop(TimeSpan interval, Func<CancellationToken, Task> action)
        {
            using var timer = new PeriodicTimer(interval);
            try { while (await timer.WaitForNextTickAsync(backgroundStop.Token)) await action(backgroundStop.Token); }
            catch (OperationCanceledException) when (backgroundStop.IsCancellationRequested) { }
        }
    }

    private static double Percentile(ConcurrentBag<double> measurements, double percentile)
    {
        double[] ordered = measurements.Order().ToArray();
        return ordered.Length == 0 ? 0 : ordered[Math.Clamp((int)Math.Ceiling(ordered.Length * percentile) - 1, 0, ordered.Length - 1)];
    }
}
