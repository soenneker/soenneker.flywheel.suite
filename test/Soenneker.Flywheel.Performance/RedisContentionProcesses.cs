using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using StackExchange.Redis;
using static Soenneker.Flywheel.Redis.Performance.RedisContentionBenchmark;

namespace Soenneker.Flywheel.Redis.Performance;

internal static class RedisContentionProcesses
{
    internal static async Task Run(int count)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 16);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        CancellationToken ct = deadline.Token;
        using var connection = await ConnectionMultiplexer.ConnectAsync(
            Environment.GetEnvironmentVariable("FLYWHEEL_TEST_REDIS") ?? "localhost:6379");
        Guid id = Guid.NewGuid();
        var workers = new List<Process>();
        try
        {
            for (int i = 0; i < count; i++)
            {
                string path = Environment.ProcessPath!;
                var info = new ProcessStartInfo(path)
                {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true
                };
                if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    info.ArgumentList.Add(typeof(RedisContentionProcesses).Assembly.Location);
                info.ArgumentList.Add("--contention-worker");
                var worker = Process.Start(info) ?? throw new InvalidOperationException("Worker failed to start.");
                workers.Add(worker);
                await worker.StandardInput.WriteLineAsync(id.ToString());
            }
            foreach (var worker in workers)
                if (await worker.StandardOutput.ReadLineAsync(ct) != "ready")
                    throw new InvalidOperationException("Worker failed during setup.");

            // All workers share one Redis namespace, with independent connections, heaps and schedulers.
            var reports = await Task.WhenAll(workers.Select(async worker =>
            {
                await worker.StandardInput.WriteLineAsync("start");
                string json = await worker.StandardOutput.ReadToEndAsync(ct);
                await worker.WaitForExitAsync(ct);
                if (worker.ExitCode != 0) throw new InvalidOperationException($"Worker exited with {worker.ExitCode}.");
                return JsonNode.Parse(json)!.AsObject();
            }));
            // Pool samples, since averaging per-process percentiles hides outliers.
            var samples = new List<double>();
            var steady = new List<double>();
            var repeats = new List<double>();
            // Equal job quotas hide starvation. Compare progress while all processes are still competing.
            double firstFinish = reports.Min(r => r["Seconds"]!.GetValue<double>()) * 1000;
            foreach (var report in reports)
            {
                foreach (var sample in report["Samples"]!.AsArray()) samples.Add(sample!.GetValue<double>());
                foreach (var sample in report["SteadySamples"]!.AsArray()) steady.Add(sample!.GetValue<double>());
                foreach (var sample in report["RepeatSamples"]!.AsArray()) repeats.Add(sample!.GetValue<double>());
                report["CompletedAtFirstFinish"] = report["CompletionTimes"]!.AsArray().Count(t => t!.GetValue<double>() <= firstFinish);
                report.Remove("CompletionTimes");
                report.Remove("RepeatSamples");
                report.Remove("Samples");
                report.Remove("SteadySamples");
            }
            samples.Sort();
            steady.Sort();
            repeats.Sort();
            int completed = reports.Sum(r => r["Completed"]!.GetValue<int>());
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                RenewalIntervalMs = reports[0]["RenewalIntervalMs"]!.GetValue<int>(),
                RenewalSpreadMs = reports[0]["RenewalSpreadMs"]!.GetValue<int>(),
                StaggeredRenewals = reports[0]["StaggeredRenewals"]!.GetValue<bool>(),
                SlowestWorkerProgress = reports.Min(r => (double)r["CompletedAtFirstFinish"]!.GetValue<int>() / r["Completed"]!.GetValue<int>()),
                WorstWorkerClaimP99Ms = reports.Max(r => r["ClaimP99Ms"]!.GetValue<double>()),
                Processes = count, Completed = completed, JobsPerSecond = completed / reports.Max(r => r["Seconds"]!.GetValue<double>()),
                ClaimConflicts = reports.Sum(r => r["ConflictsByOperation"]!["ClaimCore"]?.GetValue<long>() ?? 0),
                StaleClaims = reports.Sum(r => r["StaleClaims"]!.GetValue<long>()),
                Conflicts = reports.Sum(r => r["Conflicts"]!.GetValue<long>()),
                Timeouts = reports.Sum(r => r["Timeouts"]!.GetValue<long>()),
                SchemaOrVersionRetries = reports.Sum(r => r["SchemaOrVersionRetries"]!.GetValue<long>()),
                RenewalCount = samples.Count, RenewalP95Milliseconds = Percentile(samples, .95), RenewalP99Milliseconds = Percentile(samples, .99),
                RenewalP999Milliseconds = Percentile(samples, .999), RenewalMaxMilliseconds = Percentile(samples, 1),
                AfterFirstSecond = new { Count = steady.Count, P99Ms = Percentile(steady, .99), P999Ms = Percentile(steady, .999) },
                RepeatRenewals = new { Count = repeats.Count, P99Ms = Percentile(repeats, .99), MaxMs = Percentile(repeats, 1) },
                Workers = reports
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            foreach (Process worker in workers)
            {
                if (!worker.HasExited) worker.Kill();
                await worker.WaitForExitAsync();
                worker.Dispose();
            }
            await RedisContentionBenchmark.Cleanup(connection, "contention-" + id);
        }
    }
}
