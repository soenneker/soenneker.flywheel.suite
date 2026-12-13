using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Flywheel.Communication.Enums;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Flywheel.Redis.Tests;

public sealed partial class FlywheelRedisTests
{
    [Test]
    public ValueTask IndependentHostsCoalesceRecurringRunsAtomically(CancellationToken ct) => new(WithStore(async (store, db, ns) =>
    {
        await using var second = new RedisJobStore(_ => Task.FromResult(db), ns);
        await store.AddRecurring("scan", Request(), TimeSpan.FromHours(1), ct, coalesceOccurrences: true);
        string?[] ids = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            (i % 2 == 0 ? store : second).RunRecurring("scan", ct)));
        Check(ids.All(id => id is not null) && ids.Distinct().Count() == 1, "Hosts created overlapping executions.");
        await Task.WhenAll(store.Maintain(100, ct), second.Maintain(100, ct));
        Check((await store.List(cancellationToken: ct)).Count == 1, "Maintenance bypassed manual-run coalescing.");
        JobLease lease = (await store.Claim("first", TimeSpan.FromSeconds(30), ct))!;
        await store.Finish(lease, JobOutcome.Failed, "retry", TimeSpan.FromMinutes(1), ct);
        Check(await second.RunRecurring("scan", ct) == ids[0], "Retry released the outstanding occurrence.");
        await second.Cancel(ids[0]!, ct);
        string? next = await store.RunRecurring("scan", ct);
        Check(next is not null && next != ids[0], "Terminal occurrence was not released.");
        Check((await second.GetRecurringDefinition("scan", ct))!.Definition.CoalesceOccurrences,
            "Coalescing policy did not persist across hosts.");
    }));

    [Test]
    public ValueTask ConcurrentRenewalsKeepOwnershipAcrossKeyCacheCollisions(CancellationToken ct) => new(WithStore(async (store, db, ns) =>
    {
        // More active leases than cache slots guarantees replacement, regardless of the hash seed.
        var leases = new JobLease[65];
        TimeSpan duration = TimeSpan.FromMinutes(1);
        for (int i = 0; i < leases.Length; i++)
        {
            await store.Enqueue(Request(), ct);
            leases[i] = (await store.Claim("worker", duration, ct))!;
        }

        await using var peer = new RedisJobStore(_ => Task.FromResult(db), ns);
        LeaseStatus[] first = await Task.WhenAll(leases.Select(lease => store.Renew(lease, duration, ct)));
        Check(first.All(status => status == LeaseStatus.Renewed), "A cache collision lost ownership.");
        for (int i = 0; i < leases.Length; i += 2) await peer.Cancel(leases[i].Job.Id, ct);
        LeaseStatus[] second = await Task.WhenAll(leases.Select(lease => store.Renew(lease, duration, ct)));
        for (int i = 0; i < leases.Length; i++)
            Check(second[i] == (i % 2 == 0 ? LeaseStatus.CancellationRequested : LeaseStatus.Renewed),
                "A renewal used stale ownership or another lease's cancellation state.");
    }));

    [Test]
    public ValueTask RenewalChecksCurrentFormatBeforeExtendingOwnership(CancellationToken ct) => new(WithStore(async (store, db, ns) =>
    {
        await using var database = OpenLibrarian(db, ns);
        string id = await store.Enqueue(Request(), ct);
        JobLease lease = (await store.Claim("worker", TimeSpan.FromSeconds(30), ct))!;
        await ExecuteTestBatch(database, new([new("flywheel.control", "format", "99")]));
        try
        {
            await store.Renew(lease, TimeSpan.FromMinutes(1), ct);
            throw new Exception("Renewal accepted an unsupported storage format.");
        }
        catch (System.IO.InvalidDataException ex) when (ex.Message.Contains("format", StringComparison.Ordinal)) { }

        await ExecuteTestBatch(database, new([new("flywheel.control", "format", "5")]));
        Check((await store.Get(id, ct))!.LeaseUntil == lease.Job.LeaseUntil, "Rejected renewal changed lease expiry.");
        Check(await store.Renew(lease, TimeSpan.FromMinutes(1), ct) == LeaseStatus.Renewed, "Renewal failed after restoring format.");
    }));

    [Test]
    public ValueTask RenewalCannotOverwriteCancellationOrCompletionAcrossHosts(CancellationToken ct) => new(WithStore(async (store, db, ns) =>
    {
        await using var other = new RedisJobStore(_ => Task.FromResult(db), ns);
        for (int i = 0; i < 10; i++)
        {
            string id = await store.Enqueue(Request(), ct);
            JobLease lease = (await store.Claim("worker", TimeSpan.FromSeconds(30), ct))!;
            await Task.WhenAll(store.Renew(lease, TimeSpan.FromSeconds(30), ct), other.Cancel(id, ct));
            Check((await store.Get(id, ct))!.CancelRequested, "A point update lost concurrent cancellation.");
            await Task.WhenAll(store.Renew(lease, TimeSpan.FromSeconds(30), ct),
                other.Finish(lease, JobOutcome.Succeeded, null, TimeSpan.Zero, ct));
            Check((await store.Get(id, ct))!.State == JobState.Cancelled, "Renewal resurrected a terminal job.");
            Check(await store.Renew(lease, TimeSpan.FromSeconds(30), ct) == LeaseStatus.Lost, "Terminal owner renewed a lease.");
        }
    }));

    [Test]
    public ValueTask DefaultPolicyRecoversCrashWithoutGrantingFailureRetries(CancellationToken ct) => new(WithStore(async store =>
    {
        string id = await store.Enqueue(Request() with { Policy = new JobPolicy { InitialBackoff = TimeSpan.FromMilliseconds(1), Jitter = 0 } }, ct);
        JobLease old = (await store.Claim("crashed", TimeSpan.FromMilliseconds(50), ct))!;
        await Task.Delay(100, ct);
        await store.Maintain(100, ct);
        await Task.Delay(10, ct);
        JobLease recovered = (await store.Claim("replacement", TimeSpan.FromSeconds(30), ct))!;
        Check(recovered.Job.Id == id && recovered.Job.StaleRestartCount == 1 && recovered.Job.FailureCount == 0,
            "Crash recovery consumed the failure budget.");
        Check(!await store.Finish(old, JobOutcome.Succeeded, null, TimeSpan.Zero, ct), "Old owner was not fenced.");
        await store.Finish(recovered, JobOutcome.Failed, "failure", TimeSpan.Zero, ct);
        JobRecord result = (await store.Get(id, ct))!;
        Check(result.State == JobState.DeadLettered && result.FailureCount == 1 && result.StaleRestartCount == 1,
            "Default failure policy retried after crash recovery.");
    }));
}
