using System;
using System.Threading.Tasks;
using System.Threading;

namespace Soenneker.Flywheel.Redis.Tests;

public sealed partial class FlywheelRedisTests
{
    [Test]
    public ValueTask EmptyMaintenanceObservesWorkAddedByAnotherStore(CancellationToken ct) => new(WithStore(async (store, db, ns) =>
    {
        await store.Maintain(100, ct);
        await store.Maintain(100, ct);
        await using var peer = new RedisJobStore(_ => Task.FromResult(db), ns);
        string id = await peer.Enqueue(Request(), ct);
        var lease = await peer.Claim("peer", TimeSpan.FromMilliseconds(100), ct);
        Check(lease?.Job.Id == id, "Peer failed to claim its job.");
        await Task.Delay(150, ct);
        await store.Maintain(100, ct);
        Check((await store.Get(id, ct))?.Token != lease!.Token, "The previous empty probe hid the expired lease.");
    }));

    [Test]
    public ValueTask RecoveryPrunesNewTerminalJobsInTheSamePassWhenRetentionIsDisabled(CancellationToken cancellationToken) => new ValueTask(WithStore(async (_, db, ns) =>
    {
        var store = new RedisJobStore(_ => Task.FromResult(db), ns, retainCompletedJobs: false);
        string id = await store.Enqueue(Request(attempts: 1) with { Policy = new Soenneker.Flywheel.Communication.Dtos.JobPolicy { MaxStaleRestarts = 0 } }, cancellationToken: cancellationToken);
        Check(await store.Claim("expiring", TimeSpan.FromMilliseconds(50), cancellationToken: cancellationToken) is not null, "Claim failed");
        await Task.Delay(100, cancellationToken: cancellationToken);
        await store.Maintain(100, cancellationToken: cancellationToken);
        Check(await store.Get(id, cancellationToken: cancellationToken) is null, "Recovery retained a terminal job despite immediate cleanup");
    }));
}
