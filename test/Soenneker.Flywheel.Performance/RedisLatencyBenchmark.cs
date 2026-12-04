using System.Diagnostics;
using System.Text.Json;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis.Performance;

internal static class RedisLatencyBenchmark
{
    public static async Task Run()
    {
        string endpoint = Environment.GetEnvironmentVariable("FLYWHEEL_TEST_REDIS")
            ?? throw new InvalidOperationException("Set FLYWHEEL_TEST_REDIS to the benchmark connection string.");
        using var connection = await ConnectionMultiplexer.ConnectAsync(endpoint);
        IDatabase database = connection.GetDatabase();
        string prefix = $"flywheel:latency:{Guid.NewGuid()}";
        RedisKey[] keys = Enumerable.Range(0, 64).Select(i => (RedisKey)$"{prefix}:{i}").ToArray();
        byte[] payload = new byte[512];
        Random.Shared.NextBytes(payload);
        TimeSpan ttl = TimeSpan.FromMinutes(15);
        var results = new List<object>();
        try
        {
            foreach (RedisKey key in keys)
                await database.StringSetAsync(key, payload, ttl);

            for (int round = 1; round <= 3; round++)
            {
                foreach (int concurrency in new[] { 1, 32 })
                {
                    int iterations = concurrency == 1 ? 500 : 125;
                    var samples = new double[iterations * concurrency];
                    long started = Stopwatch.GetTimestamp();
                    await Task.WhenAll(Enumerable.Range(0, concurrency).Select(async lane =>
                    {
                        for (int i = 0; i < iterations; i++)
                        {
                            RedisKey key = keys[(lane + i) % keys.Length];
                            long commandStart = Stopwatch.GetTimestamp();
                            if (i % 5 == 0)
                            {
                                if (!await database.StringSetAsync(key, payload, ttl))
                                    throw new InvalidOperationException("Redis did not acknowledge the write.");
                            }
                            else if (await database.StringGetAsync(key) != (RedisValue)payload)
                                throw new InvalidOperationException("Redis returned an unexpected payload.");

                            samples[lane * iterations + i] = Stopwatch.GetElapsedTime(commandStart).TotalMilliseconds;
                        }
                    }));
                    TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
                    Array.Sort(samples);
                    double Percentile(double p) => samples[(int)Math.Ceiling(samples.Length * p) - 1];
                    results.Add(new { round, concurrency, operations = samples.Length, p50ms = Percentile(.50),
                        p95ms = Percentile(.95), p99ms = Percentile(.99), operationsPerSecond = samples.Length / elapsed.TotalSeconds });
                }
            }
        }
        finally
        {
            // Individual deletes work with Redis cluster keys in different hash slots.
            await Task.WhenAll(keys.Select(key => database.KeyDeleteAsync(key)));
        }

        string json = JsonSerializer.Serialize(new { region = Environment.GetEnvironmentVariable("REGION_NAME"),
            payloadBytes = payload.Length, readPercent = 80, results }, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
        string? output = Environment.GetEnvironmentVariable("FLYWHEEL_BENCHMARK_OUTPUT");
        if (!string.IsNullOrWhiteSpace(output))
            await File.WriteAllTextAsync(output, json);
    }
}
