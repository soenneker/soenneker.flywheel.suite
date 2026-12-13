using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Core.Options;
using Soenneker.Flywheel.Core.Registrars;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis.Tests;

public sealed partial class FlywheelRedisTests
{
    [Test]
    public ValueTask ConnectionFactoryUsesCallerOwnedMultiplexer(CancellationToken cancellationToken) => new(WithStore(async (observer, db, ns) =>
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IConnectionMultiplexer>("jobs", db.Multiplexer);
        services.AddFlywheel().AddRedis(options =>
        {
            options.ConnectionString = "";
            options.Namespace = ns;
            options.Database = db.Database;
        }, connectionFactory: (sp, ct) => ValueTask.FromResult(sp.GetRequiredKeyedService<IConnectionMultiplexer>("jobs")));

        string id;
        await using (var provider = services.BuildServiceProvider())
            id = await provider.GetRequiredService<RedisJobStore>().Enqueue(Request(), cancellationToken: cancellationToken);

        Check(await observer.Get(id, cancellationToken: cancellationToken) is not null, "Job missing from the caller-owned connection.");
    }));

    [Test]
    public ValueTask ReleaseIsolationSeparatesJobsDeduplicationAndSchedulesFromOldWorkers(CancellationToken cancellationToken) => new ValueTask(WithStore(async (legacy, db, ns) =>
    {
        ServiceProvider Open(string version)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddFlywheel(o => { o.ApplicationVersion = version; o.IsolateApplicationVersion = true; })
                .AddRedis(o => { o.Namespace = ns; o.ConnectionString = Environment.GetEnvironmentVariable("FLYWHEEL_TEST_REDIS") ?? "localhost:6379"; });
            return services.BuildServiceProvider();
        }
        string[] releases = ["v1", "v2"];
        try
        {
            await using var oldServices = Open(releases[0]);
            await using var newServices = Open(releases[1]);
            await using var peerServices = Open(releases[1]);
            var oldStore = oldServices.GetRequiredService<RedisJobStore>();
            var newStore = newServices.GetRequiredService<RedisJobStore>();
            var peer = peerServices.GetRequiredService<RedisJobStore>();
            var request = Request() with { IdempotencyKey = "same-key" };
            string newer = await newStore.Enqueue(request, cancellationToken: cancellationToken);
            Check(await oldStore.Claim("old", TimeSpan.FromMinutes(1), cancellationToken: cancellationToken) is null, "Old release consumed new work.");
            Check(await legacy.Claim("legacy", TimeSpan.FromMinutes(1), cancellationToken: cancellationToken) is null, "Unmodified legacy worker consumed new work.");
            Check(await oldStore.Get(newer, cancellationToken: cancellationToken) is null && await legacy.Get(newer, cancellationToken: cancellationToken) is null, "Jobs leaked across releases.");
            Check(await peer.Enqueue(request, cancellationToken: cancellationToken) == newer, "Same-release deduplication was lost.");
            string older = await oldStore.Enqueue(request, cancellationToken: cancellationToken);
            Check(older != newer, "Deduplication collided across releases.");
            Check((await peer.Claim("peer", TimeSpan.FromMinutes(1), cancellationToken: cancellationToken))!.Job.Id == newer, "Same-release peer cannot claim work.");
            Check(await oldStore.AddRecurring("same-schedule", Request(), TimeSpan.FromHours(1), cancellationToken: cancellationToken), "Old schedule registration failed.");
            Check(await newStore.AddRecurring("same-schedule", Request(), TimeSpan.FromHours(1), cancellationToken: cancellationToken), "New schedule collided with old release.");
            Check((await newStore.List(cancellationToken: cancellationToken)).Count == 1 && (await oldStore.List(cancellationToken: cancellationToken)).Count == 1, "Dashboard list crossed a release boundary.");
        }
        finally
        {
            foreach (string version in releases)
            {
                string isolated = new FlywheelOptions { ApplicationVersion = version, IsolateApplicationVersion = true }.GetStorageName(ns);
                string prefix = LibrarianPrefix(isolated);
                IServer server = db.Multiplexer.GetServer((await db.IdentifyEndpointAsync(prefix + "clock"))!);
                await foreach (RedisKey key in server.KeysAsync(pattern: prefix + "*")) await db.KeyDeleteAsync(key);
            }
        }
    }));

    [Test]
    public ValueTask FirstWritePreparesLeaseAndMaintenanceIndexes(CancellationToken ct) => new(WithStore(async (store, db, ns) =>
    {
        await store.Enqueue(Request(), ct);
        string prefix = LibrarianPrefix(ns);
        Check(await db.SetContainsAsync(prefix + "flywheel.running:schema", "value.leaseUntil"),
            "Lease recovery would have to build an index while leases are renewing.");
        foreach (string path in new[] { "value.targetNodeId", "completedAt" })
            Check(await db.SetContainsAsync(prefix + "flywheel.jobs:schema", path),
                $"Job maintenance index {path} was missing after initialization.");
    }));

    [Test]
    public ValueTask BlockedRenewalAllowsIndependentProgressAndDrainsOnDispose(CancellationToken ct) => new(WithStore(async (writer, db, ns) =>
    {
        TimeSpan duration = TimeSpan.FromSeconds(30);
        async Task<JobLease> Seed()
        {
            await writer.Enqueue(Request(), cancellationToken: ct);
            return (await writer.Claim("running", duration, ct))!;
        }

        // Two of at most 17 distinct jobs must collide under the old 16-way mapping.
        var buckets = new JobLease?[16];
        JobLease first, peer;
        while (true)
        {
            peer = await Seed();
            int bucket = StringComparer.Ordinal.GetHashCode(peer.Job.Id) & 15;
            if (buckets[bucket] is { } previous)
            {
                first = previous;
                break;
            }
            buckets[bucket] = peer;
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var reader = new RedisJobStore(async token =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return db;
        }, ns);
        Task<LeaseStatus> blocked = reader.Renew(first, duration, ct);
        Task disposing;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            using (var duplicate = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                Task<LeaseStatus> queued = reader.Renew(first, duration, duplicate.Token);
                Check(Volatile.Read(ref calls) == 1, "The same job entered two renewal sessions.");
                await duplicate.CancelAsync();
                try { await queued; throw new Exception("Queued renewal ignored cancellation."); }
                catch (OperationCanceledException) when (duplicate.IsCancellationRequested) { }
            }
            Check(await reader.Renew(peer, duration, ct).WaitAsync(TimeSpan.FromSeconds(3), ct) == LeaseStatus.Renewed,
                "A blocked lease delayed an independent renewal.");
            disposing = reader.DisposeAsync().AsTask();
            Check(!disposing.IsCompleted, "Disposal did not wait for an active renewal.");
        }
        finally { release.TrySetResult(); }
        Check(await blocked == LeaseStatus.Renewed, "Disposal interrupted a renewal in progress.");
        await disposing.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }));

    [Test]
    public ValueTask WarmClaimRejectsAPriorityChangeBetweenSelectionAndCommit(CancellationToken ct) => new(WithStore(async (writer, db, ns) =>
    {
        IDatabase wrapped = DispatchProxy.Create<IDatabase, ContendedDatabase>();
        var proxy = (ContendedDatabase)wrapped;
        proxy.Inner = db;
        await using var reader = new RedisJobStore(_ => Task.FromResult(wrapped), ns);
        var duration = TimeSpan.FromMinutes(1);
        var request = Request() with { Name = "process-日本語" };
        await writer.Enqueue(request, ct);
        Check(await reader.Claim("warm", duration, ct) is not null, "Could not warm claim selection.");
        string original = await reader.Enqueue(request with { Payload = "123" }, ct);
        string? urgent = null;
        proxy.AfterRange = async () =>
        {
            proxy.AfterRange = null;
            urgent = await writer.Enqueue(request with
            {
                Payload = "456", Policy = new JobPolicy { Priority = JobPriority.Critical }
            }, ct);
        };
        JobLease? first = await reader.Claim("race", duration, ct);
        Check(urgent is not null && first?.Job.Id == urgent && first.Job.Payload == "456",
            "The stale selection bypassed priority or attached the wrong payload.");
        JobLease? second = await reader.Claim("next", duration, ct);
        Check(second?.Job.Id == original && second.Job.Payload == "123", "The original job was lost or corrupted.");
        Check(await writer.Claim("empty", duration, ct) is null, "A job was claimed twice.");
    }));

    [Test]
    public ValueTask ContinuousEnqueuesCannotHoldTheClaimGatePastTheRenewalDeadline(CancellationToken cancellationToken) => new ValueTask(WithStore(async (writer, db, ns) =>
    {
        IDatabase wrapped = DispatchProxy.Create<IDatabase, ContendedDatabase>();
        var proxy = (ContendedDatabase)wrapped;
        proxy.Inner = db;
        await using var reader = new RedisJobStore(_ => Task.FromResult(wrapped), ns, operationTimeout: TimeSpan.FromMilliseconds(200));
        await writer.Enqueue(Request(), cancellationToken: cancellationToken);
        await writer.Enqueue(Request(), cancellationToken: cancellationToken);
        JobLease running = (await reader.Claim("running", TimeSpan.FromSeconds(3), cancellationToken: cancellationToken))!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.AfterRange = async () =>
        {
            entered.TrySetResult();
            await writer.Enqueue(Request() with { Delay = TimeSpan.FromHours(1) }, cancellationToken: cancellationToken);
            await Task.Delay(10, cancellationToken: cancellationToken);
        };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<JobLease?> claiming = reader.Claim("contended", TimeSpan.FromSeconds(3), limit.Token);
        try
        {
            await entered.Task.WaitAsync(limit.Token);
            using var renewalDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            Check(await reader.Renew(running, TimeSpan.FromSeconds(3), renewalDeadline.Token) == LeaseStatus.Renewed,
                "Contended claim starved a running job's renewal.");
            try { await claiming; throw new Exception("Continuously changing index unexpectedly produced a claim."); }
            catch (TimeoutException) { }
        }
        finally
        {
            proxy.AfterRange = null;
            await limit.CancelAsync();
            try { await claiming; } catch (TimeoutException) { } catch (OperationCanceledException) { }
        }
        Check(await reader.Finish(running, JobOutcome.Succeeded, null, TimeSpan.Zero, cancellationToken: cancellationToken), "Storage did not recover after contention.");
    }));

    public class ContendedDatabase : DispatchProxy
    {
        public IDatabase Inner = null!;
        public Func<Task>? AfterRange;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            object? result = method!.Invoke(Inner, args);
            bool dispatchRead = method.Name == "ExecuteAsync" && args?[0] is "ZRANGEBYLEX" && args[1] is object[] values &&
                values[0].ToString()!.Contains("flywheel.dispatch:index:", StringComparison.Ordinal);
            if (method.Name == "ScriptEvaluateAsync" && args?[1] is RedisKey[] keys)
                foreach (RedisKey key in keys)
                    if (key.ToString().Contains("flywheel.dispatch:index:", StringComparison.Ordinal)) { dispatchRead = true; break; }
            return dispatchRead ? After((Task<RedisResult>)result!) : result;
        }
        private async Task<RedisResult> After(Task<RedisResult> task)
        {
            RedisResult result = await task;
            if (AfterRange is { } callback) await callback();
            return result;
        }
    }
}
