using Microsoft.Extensions.DependencyInjection;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.File.Registrars;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Text.Json;
using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Flywheel.Communication.Logging.Dtos;
using Soenneker.Flywheel.Communication.Requests;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis.Performance;

public static class RedisOperationsBenchmark
{
    public static async Task Run()
    {
        // Process-wide allocations include Redis client work on background threads. Run against an isolated idle server.
        using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("FLYWHEEL_TEST_REDIS") ?? "localhost:16379");
        IDatabase db = connection.GetDatabase();
        IServer server = connection.GetServer((await db.IdentifyEndpointAsync("performance"))!);
        var commandKinds = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (RedisResult entry in (RedisResult[])(await db.ExecuteAsync("COMMAND"))!)
        {
            var description = (RedisResult[])entry!;
            string[] flags = (string[])description[2]!;
            bool writes = Array.IndexOf(flags, "write") >= 0;
            if (writes || Array.IndexOf(flags, "readonly") >= 0)
                commandKinds[(string)description[0]!] = writes;
        }
        var results = new List<object>();
        string payload = JsonSerializer.Serialize(new { Value = new string('x', 4096) });
        EnqueueRequest Request(string name = "work") => new(name, payload, new JobPolicy(), TimeSpan.Zero);

        await Scenario("idle", async (store, measure) => await measure(() => store.Claim("idle", TimeSpan.FromMinutes(10)), 100));
        await Scenario("claim", async (store, measure) =>
        {
            for (int i = 0; i < 150; i++) await store.Enqueue(Request());
            await measure(async () =>
            {
                if (await store.Claim("worker", TimeSpan.FromMinutes(10)) is null) throw new Exception("Claim failed");
            }, 100);
        });
        await Scenario("claim-filtered", async (store, measure) =>
        {
            await store.Enqueue(Request("other"));
            for (int i = 0; i < 150; i++) await store.Enqueue(Request());
            var names = new HashSet<string>(StringComparer.Ordinal) { "work" };
            await measure(async () =>
            {
                if ((await store.ClaimForWorker("worker", TimeSpan.FromMinutes(10), "v1", names))?.Job.Name != "work")
                    throw new Exception("Filtered claim failed");
            }, 100);
        });
        await Scenario("history", async (store, measure) =>
        {
            await store.Enqueue(Request());
            var end = DateTimeOffset.UtcNow;
            await measure(() => store.GetHistory(end.AddMinutes(-10), end), 100);
        });
        foreach (var (scenario, outcome, maxAttempts) in new[] { ("finish-succeeded", JobOutcome.Succeeded, 1),
                     ("finish-dead-lettered", JobOutcome.Failed, 1), ("finish-retry", JobOutcome.Failed, 2) })
        {
            await Scenario(scenario, async (store, measure) =>
            {
                var leases = new Queue<JobLease>();
                for (int i = 0; i < 150; i++)
                {
                    await store.Enqueue(Request() with { Policy = new JobPolicy { MaxAttempts = maxAttempts } });
                    leases.Enqueue(await store.Claim("worker", TimeSpan.FromMinutes(10)) ?? throw new Exception("Claim failed"));
                }
                await measure(async () =>
                {
                    if (!await store.Finish(leases.Dequeue(), outcome, null, TimeSpan.Zero)) throw new Exception("Completion failed");
                }, 100);
            });
        }
        await Scenario("get", async (store, measure) =>
        {
            string id = await store.Enqueue(Request());
            await measure(async () =>
            {
                if ((await store.Get(id))?.Payload != payload) throw new Exception("Job read failed");
            }, 100);
        });
        await Scenario("idle-maintenance", async (store, measure) => await measure(() => store.Maintain(100), 100));
        await Scenario("maintenance-future-job", async (store, measure) =>
        {
            await store.Enqueue(Request() with { Delay = TimeSpan.FromHours(1) });
            await measure(() => store.Maintain(100), 100);
        });
        await Scenario("queue-counts", async (store, measure) =>
        {
            await store.Enqueue(Request());
            await measure(() => store.GetQueueCounts(), 100);
        });
        await Scenario("running-count", async (store, measure) =>
        {
            await store.Enqueue(Request());
            await measure(() => store.GetRunningCount(), 100);
        });
        await Scenario("dashboard-counts", async (store, measure) =>
        {
            await store.Enqueue(Request());
            await store.Enqueue(Request());
            var finished = (await store.Claim("worker", TimeSpan.FromMinutes(5)))!;
            await store.Finish(finished, JobOutcome.Succeeded, null, TimeSpan.Zero);
            await store.Claim("worker", TimeSpan.FromMinutes(5));
            await measure(async () =>
            {
                if (await store.GetDashboardCounts() != (1L, 0L, 1L, 0L)) throw new Exception("Incorrect dashboard counts");
            }, 100);
        });
        await Scenario("servers-20", async (store, measure) =>
        {
            for (int i = 0; i < 20; i++) await store.Heartbeat("host-" + i, 1, TimeSpan.FromMinutes(5));
            await measure(() => store.ListServers(), 100);
        });
        await Scenario("idle-recorder", async (store, measure) =>
        {
            Func<System.Threading.CancellationToken, Task<bool>> record = store.SampleLiveActivity;
            await measure(() => record(default), 100);
        });
        await Scenario("backlog-1000", async (store, measure) =>
        {
            for (int i = 0; i < 1000; i++) await store.Enqueue(Request());
            await measure(async () =>
            {
                JobLease lease = (await store.Claim("backlog", TimeSpan.FromMinutes(10)))!;
                if (!await store.Finish(lease, JobOutcome.Failed, null, TimeSpan.Zero)) throw new Exception("Completion failed");
            }, 100);
        });
        await Scenario("renew", async (store, measure) =>
        {
            await store.ConfigureMethod("work", new MethodPolicy { MaxConcurrency = 1 });
            await store.Enqueue(Request());
            JobLease lease = (await store.Claim("renew", TimeSpan.FromMinutes(10)))!;
            await measure(async () =>
            {
                if (await store.Renew(lease, TimeSpan.FromMinutes(10)) != LeaseStatus.Renewed) throw new Exception("Renew failed");
            }, 100);
        });
        await Scenario("heartbeat", async (store, measure) =>
            await measure(() => store.Heartbeat("worker", 1, TimeSpan.FromMinutes(5)), 100));
        await Scenario("progress", async (store, measure) =>
        {
            await store.Enqueue(Request());
            JobLease lease = (await store.Claim("worker", TimeSpan.FromMinutes(10)))!;
            int progress = 0;
            await measure(async () =>
            {
                if (!await store.SetProgress(lease, ++progress % 101, null)) throw new Exception("Progress update failed");
            }, 100);
        });
        await Scenario("concurrency-100", async (store, measure) =>
        {
            await store.ConfigureMethod("work", new MethodPolicy { MaxConcurrency = 101 });
            for (int i = 0; i < 101; i++) await store.Enqueue(Request());
            for (int i = 0; i < 100; i++)
                if (await store.Claim("running-" + i, TimeSpan.FromMinutes(10)) is null)
                    throw new Exception("Could not populate running jobs");
            // Keep exactly one pending job throughout warmup and measurement.
            await measure(async () =>
            {
                JobLease lease = (await store.Claim("concurrency", TimeSpan.FromMinutes(10)))!;
                if (!await store.Finish(lease, JobOutcome.Succeeded, null, TimeSpan.Zero)) throw new Exception("Completion failed");
                await store.Enqueue(Request());
            }, 100);
        });
        await Scenario("logs-50", async (store, measure) =>
        {
            await store.Enqueue(Request());
            JobLease lease = (await store.Claim("logs", TimeSpan.FromMinutes(10)))!;
            JobLogMessage[] messages = Enumerable.Range(0, 50).Select(i => new Soenneker.Flywheel.Communication.Logging.Dtos.JobLogMessage("Information", "performance", "message " + i)).ToArray();
            await measure(async () => { if (!await store.AppendLogs(lease, messages)) throw new Exception("Log append failed"); }, 50);
        });
        string json = JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
        string? outputPath = Environment.GetEnvironmentVariable("FLYWHEEL_BENCHMARK_OUTPUT");
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            await using ServiceProvider services = new ServiceCollection().AddLogging().AddFileUtilAsSingleton().BuildServiceProvider();
            await services.GetRequiredService<IFileUtil>().Write(outputPath, json);
        }

        async Task Scenario(string name, Func<RedisJobStore, Func<Func<Task>, int, Task>, Task> run)
        {
            string ns = "performance-" + Guid.NewGuid().ToString("N");
            string prefix = FlywheelRedisOptions.StoragePrefix("flywheel") + ":{" + ns + "}:containers:";
            var store = new RedisJobStore(_ => Task.FromResult(db), ns);
            try
            {
                await run(store, async (operation, iterations) =>
                {
                    const int warmupIterations = 50;
                    for (int i = 0; i < warmupIterations; i++) await operation();
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    using Process process = Process.GetCurrentProcess();
                    double redisCpu = await RedisCpu();
                    var initialData = await DataCommands();
                    long commands = await Commands();
                    TimeSpan processCpu = process.TotalProcessorTime;
                    long allocated = GC.GetTotalAllocatedBytes(true);
                    long clientOperations = connection.OperationCount;
                    long started = Stopwatch.GetTimestamp();
                    for (int i = 0; i < iterations; i++) await operation();
                    double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    clientOperations = connection.OperationCount - clientOperations;
                    long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
                    double cpuMilliseconds = (process.TotalProcessorTime - processCpu).TotalMilliseconds;
                    long commandCount = await Commands() - commands - 1; // Exclude the ending INFO.
                    var finalData = await DataCommands();
                    double redisCpuMilliseconds = (await RedisCpu() - redisCpu) * 1000;
                    results.Add(new { Scenario = name, WarmupIterations = warmupIterations, Iterations = iterations, MillisecondsPerOperation = elapsed / iterations,
                        ClientCommandsPerOperation = (double)clientOperations / iterations, BytesPerOperation = bytes / iterations, RedisCommandsPerOperation = (double)commandCount / iterations,
                        RedisReadCommandsPerOperation = (double)(finalData.Reads - initialData.Reads) / iterations,
                        RedisWriteCommandsPerOperation = (double)(finalData.Writes - initialData.Writes) / iterations,
                        ProcessCpuMillisecondsPerOperation = cpuMilliseconds / iterations,
                        RedisCpuMillisecondsPerOperation = redisCpuMilliseconds / iterations });
                });
            }
            finally
            {
                await store.DisposeAsync();
                await foreach (RedisKey key in server.KeysAsync(pattern: prefix + "*")) await db.KeyDeleteAsync(key);
            }
        }
        async Task<(long Reads, long Writes)> DataCommands()
        {
            long reads = 0, writes = 0;
            foreach (var pair in (await server.InfoAsync("commandstats")).SelectMany(group => group))
            {
                const string prefix = "cmdstat_";
                if (!pair.Key.StartsWith(prefix, StringComparison.Ordinal) || !commandKinds.TryGetValue(pair.Key[prefix.Length..], out bool write)) continue;
                string first = pair.Value.Split(',', 2)[0];
                long calls = long.Parse(first.AsSpan("calls=".Length), System.Globalization.CultureInfo.InvariantCulture);
                if (write) writes += calls;
                else reads += calls;
            }
            return (reads, writes);
        }

        async Task<long> Commands()
        {
            IGrouping<string, KeyValuePair<string, string>>[] info = await server.InfoAsync("stats");
            return long.Parse(info.SelectMany(group => group).Single(pair => pair.Key == "total_commands_processed").Value);
        }
        async Task<double> RedisCpu()
        {
            IGrouping<string, KeyValuePair<string, string>>[] info = await server.InfoAsync("cpu");
            return info.SelectMany(group => group).Where(pair => pair.Key is "used_cpu_user" or "used_cpu_sys")
                .Sum(pair => double.Parse(pair.Value, System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
