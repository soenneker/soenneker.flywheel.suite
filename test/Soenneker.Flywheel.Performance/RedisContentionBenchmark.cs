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
        bool worker = Environment.GetCommandLineArgs().Contains("--contention-worker");
        if (!worker && int.TryParse(Environment.GetEnvironmentVariable("FLYWHEEL_BENCHMARK_PROCESSES"), out int processes) && processes > 1)
        {
            await RedisContentionProcesses.Run(processes);
            return;
        }
        int jobsPerHost = int.TryParse(Environment.GetEnvironmentVariable("FLYWHEEL_BENCHMARK_JOBS_PER_HOST"), out int jobs) && jobs > 0
            ? jobs : 30;
        int hostCount = int.TryParse(Environment.GetEnvironmentVariable("FLYWHEEL_BENCHMARK_HOSTS"), out int hosts) ? hosts : 4;
        int perHost = int.TryParse(Environment.GetEnvironmentVariable("FLYWHEEL_LEASES_PER_HOST"), out int leasesPerHost) ? leasesPerHost : 1;
        if (hostCount is < 1 or > 64 || perHost is < 1 or > 256) throw new ArgumentOutOfRangeException();
        int intervalMs = Setting("FLYWHEEL_RENEWAL_INTERVAL_MS", 100, 1, 10000);
        int defaultSpread = Environment.GetEnvironmentVariable("FLYWHEEL_STAGGER_RENEWALS") == "1" ? Math.Min(intervalMs / 4, 250) : 0;
        int spreadMs = Setting("FLYWHEEL_RENEWAL_SPREAD_MS", defaultSpread, 0, intervalMs - 1);
        bool profile = Environment.GetEnvironmentVariable("FLYWHEEL_PROFILE_RENEWALS") == "1";
        var traces = new ConcurrentBag<RenewalTrace>();
        var active = new AsyncLocal<RenewalTrace?>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(
            Environment.GetEnvironmentVariable("FLYWHEEL_TEST_REDIS") ?? "localhost:6379");
        if (profile) connection.RegisterProfiler(() => active.Value?.Session!);
        IDatabase db = connection.GetDatabase();
        string ns = "contention-" + (worker ? Guid.Parse((await Console.In.ReadLineAsync(ct))!) : Guid.NewGuid());
        string workerPrefix = worker ? Environment.ProcessId + "-" : "";
        var stores = Enumerable.Range(0, hostCount).Select(_ => new RedisJobStore(_ => Task.FromResult(db), ns)).ToArray();
        long conflicts = 0, timeouts = 0, schemaOrVersionRetries = 0, staleClaims = 0;
        var conflictsByOperation = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Soenneker.Flywheel.Storage" ||
                instrument.Meter.Name == "Soenneker.Librarian.Redis" &&
                (instrument.Name == "librarian.redis.batch.conflicts" || profile && instrument.Name == "librarian.redis.batch.wait"))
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
            if (instrument.Name == "flywheel.storage.stale_claims") Interlocked.Add(ref staleClaims, value);
            if (instrument.Name == "flywheel.storage.timeouts") Interlocked.Add(ref timeouts, value);
        });
        if (profile) listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (active.Value is not { } trace) return;
            if (instrument.Name == "flywheel.storage.gate_wait") trace.GateMs += value;
            if (instrument.Name == "librarian.redis.batch.wait") trace.BatchWaitMs = (trace.BatchWaitMs ?? 0) + value;
        });
        listener.Start();
        var renewals = new ConcurrentBag<(double StartMs, double DurationMs, bool First)>();
        var operations = new ConcurrentBag<double>();
        var claimTimes = new double[hostCount * jobsPerHost];
        var completionTimes = worker ? new double[claimTimes.Length] : null;
        using var backgroundStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var background = new List<Task>();
        try
        {
            var leases = new JobLease[hostCount * perHost];
            for (int i = 0; i < leases.Length; i++)
            {
                int index = i % hostCount;
                await stores[index].Enqueue(new EnqueueRequest("heartbeat", "{}", new JobPolicy(), TimeSpan.Zero), ct);
                leases[i] = await stores[index].Claim(workerPrefix + "host-" + index, TimeSpan.FromSeconds(30), ct)
                    ?? throw new InvalidOperationException("Unable to seed renewal load.");
            }
            if (worker)
            {
                Console.WriteLine("ready");
                if (await Console.In.ReadLineAsync(ct) != "start") throw new InvalidOperationException("Missing start signal.");
            }
            long origin = Stopwatch.GetTimestamp();
            for (int i = 0; i < leases.Length; i++)
            {
                RedisJobStore host = stores[i % hostCount];
                JobLease lease = leases[i];
                bool firstRenewal = true;
                background.Add(Loop(TimeSpan.FromMilliseconds(intervalMs), async token =>
                {
                    if (profile) active.Value = new RenewalTrace();
                    long start = Stopwatch.GetTimestamp();
                    if (await host.Renew(lease, TimeSpan.FromSeconds(30), token) != LeaseStatus.Renewed)
                        throw new InvalidOperationException("A live lease was lost under contention.");
                    double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    renewals.Add((Stopwatch.GetElapsedTime(origin, start).TotalMilliseconds, elapsedMs, firstRenewal));
                    firstRenewal = false;
                    if (active.Value is { } trace)
                    {
                        active.Value = null;
                        trace.Finish(origin, elapsedMs);
                        traces.Add(trace);
                    }
                }, spreadMs > 0));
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
                    string id = await host.Enqueue(new EnqueueRequest("work", "{}", new JobPolicy(), TimeSpan.Zero), ct);
                    long claimStart = Stopwatch.GetTimestamp();
                    JobLease? lease = await host.Claim(workerPrefix + "worker-" + index, TimeSpan.FromSeconds(30), ct);
                    claimTimes[index * jobsPerHost + i] = Stopwatch.GetElapsedTime(claimStart).TotalMilliseconds;
                    if (lease is null)
                    {
                        var submitted = await host.Get(id, ct);
                        var clock = (RedisResult[])(await db.ExecuteAsync("TIME"))!;
                        long time = (long)clock[0] * 1000 + (long)clock[1] / 1000;
                        throw new InvalidOperationException($"Empty claim at cycle {i}. Submitted job state {submitted?.State}, due {submitted?.DueAt}, Redis time {time}.");
                    }
                    if (!await host.Finish(lease, JobOutcome.Succeeded, null, TimeSpan.Zero, ct))
                        throw new InvalidOperationException("Completion lost ownership.");
                    if (completionTimes is not null) completionTimes[index * jobsPerHost + i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    operations.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
            }));
            double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
            pauseTicks = GC.GetTotalPauseDuration().Ticks - pauseTicks;
            allocated = GC.GetTotalAllocatedBytes(true) - allocated;
            requests = connection.OperationCount - requests;
            await backgroundStop.CancelAsync();
            await Task.WhenAll(background);
            Array.Sort(claimTimes);
            double[] all = renewals.Select(r => r.DurationMs).Order().ToArray();
            double[] repeats = renewals.Where(r => !r.First).Select(r => r.DurationMs).Order().ToArray();
            double[] steady = renewals.Where(r => r.StartMs >= 1000).Select(r => r.DurationMs).Order().ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                RenewalIntervalMs = intervalMs, RenewalSpreadMs = spreadMs, StaggeredRenewals = spreadMs > 0,
                ClaimP99Ms = Percentile(claimTimes, .99), ClaimMaxMs = claimTimes[^1], CompletionTimes = completionTimes,
                StaleClaims = staleClaims, Hosts = stores.Length, LeasesPerHost = perHost, SchemaOrVersionRetries = schemaOrVersionRetries,
                RenewalsOverTwoCommands = profile ? traces.Count(t => t.Commands > 2) : (int?)null,
                BatchWaitP99Ms = Percentile(traces.Where(t => t.BatchWaitMs.HasValue).Select(t => t.BatchWaitMs.GetValueOrDefault()).Order().ToArray(), .99),
                MaxRenewalCommands = traces.Max(t => (int?)t.Commands),
                MaxGateMs = traces.Max(t => (double?)t.GateMs), MaxBatchWaitMs = traces.Max(t => t.BatchWaitMs),
                RenewalProfile = traces.OrderByDescending(t => t.TotalMs).Take(8), Completed = operations.Count, Seconds = elapsed,
                BytesPerJob = allocated / operations.Count, ClientOperationsPerJob = (double)requests / operations.Count,
                GcPauseMilliseconds = TimeSpan.FromTicks(pauseTicks).TotalMilliseconds, ConflictsByOperation = conflictsByOperation,
                JobsPerSecond = operations.Count / elapsed, Conflicts = conflicts, Timeouts = timeouts,
                CycleP95Milliseconds = Percentile(operations.Order().ToArray(), .95), RenewalCount = renewals.Count,
                RenewalP99Milliseconds = Percentile(all, .99),
                RenewalP999Milliseconds = Percentile(all, .999),
                AfterFirstSecond = new { Count = steady.Length, P99Ms = Percentile(steady, .99), P999Ms = Percentile(steady, .999) },
                RepeatRenewals = new { Count = repeats.Length, P99Ms = Percentile(repeats, .99), MaxMs = Percentile(repeats, 1) },
                RepeatSamples = worker ? repeats : null,
                Samples = worker ? all : null, SteadySamples = worker ? steady : null,
                RenewalP95Milliseconds = Percentile(all, .95), RenewalMaxMilliseconds = Percentile(all, 1)
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            await backgroundStop.CancelAsync();
            try { await Task.WhenAll(background); }
            finally
            {
                foreach (var store in stores) await store.DisposeAsync();
                if (!worker) await Cleanup(connection, ns);
            }
        }
        async Task Loop(TimeSpan interval, Func<CancellationToken, Task> action, bool advanceFirst = false)
        {
            TimeSpan first = advanceFirst ? interval - TimeSpan.FromTicks(Random.Shared.Next(spreadMs * (int)TimeSpan.TicksPerMillisecond + 1)) : interval;
            using var timer = new PeriodicTimer(first);
            try
            {
                while (await timer.WaitForNextTickAsync(backgroundStop.Token))
                {
                    if (advanceFirst)
                    {
                        timer.Period = interval;
                        advanceFirst = false;
                    }
                    await action(backgroundStop.Token);
                }
            }
            catch (OperationCanceledException) when (backgroundStop.IsCancellationRequested) { }
        }
    }

    private static int Setting(string name, int fallback, int minimum, int maximum)
    {
        if (Environment.GetEnvironmentVariable(name) is not { } raw) return fallback;
        if (!int.TryParse(raw, out int value) || value < minimum || value > maximum)
            throw new ArgumentOutOfRangeException(name, raw, $"Expected an integer from {minimum} through {maximum}.");
        return value;
    }

    internal static async Task Cleanup(ConnectionMultiplexer connection, string ns)
    {
        IDatabase db = connection.GetDatabase();
        string prefix = FlywheelRedisOptions.StoragePrefix("flywheel") + ":{" + ns + "}:containers:";
        IServer server = connection.GetServer((await db.IdentifyEndpointAsync(prefix))!);
        await foreach (RedisKey key in server.KeysAsync(db.Database, prefix + "*")) await db.KeyDeleteAsync(key);
    }

    internal static double? Percentile(IReadOnlyList<double> ordered, double percentile) =>
        ordered.Count == 0 ? null : ordered[(int)Math.Ceiling(ordered.Count * percentile) - 1];
}
