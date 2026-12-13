using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Soenneker.Flywheel.Communication.Responses;
using System.Threading;
using Soenneker.Flywheel.Communication.Dtos;

namespace Soenneker.Flywheel.Redis.Tests;

public sealed partial class FlywheelRedisTests
{
    [Test]
    public ValueTask ServerListGroupsActiveJobsAndPayloadsByOwner(CancellationToken ct) => new(WithStore(async store =>
    {
        foreach (string owner in new[] { "a", "b", "empty" }) await store.Heartbeat(owner, 1, TimeSpan.FromMinutes(2), ct);
        foreach (string owner in new[] { "a", "b", "unlisted" })
        {
            string payload = "\"" + owner + "\"";
            string id = await store.Enqueue(Request() with { Payload = payload }, ct);
            Check((await store.Claim(owner, TimeSpan.FromMinutes(2), ct))?.Job.Id == id, "Claim failed.");
        }
        var servers = (await store.ListServers(cancellationToken: ct)).ToDictionary(server => server.Id);
        Check(servers.Count == 3 && servers["empty"].RunningJobs.Count == 0, "Idle server or unlisted owner was misreported.");
        foreach (string owner in new[] { "a", "b" })
            Check(servers[owner].RunningJobs.Single().Payload == "\"" + owner + "\"", "The job or payload was assigned to the wrong owner.");
    }));

    [Test]
    public ValueTask HeartbeatSamplesOnlyLiveLeasesForItsOwner(CancellationToken ct) => new(WithStore(async (store, db, ns) =>
    {
        const string owner = "worker!雪";
        TimeSpan ttl = TimeSpan.FromMinutes(2);
        await using var database = OpenLibrarian(db, ns);
        await (await database.GetContainer("flywheel.jobs", ct)).EnsureIndex("value.owner", ct);
        await (await database.GetContainer("flywheel.running", ct)).EnsureIndex("value.leaseUntil", ct);
        await store.Enqueue(Request(), ct);
        Check(await store.Claim(owner, ttl, ct) is not null, "Missing active job.");
        await store.Heartbeat(owner, 2, ttl, ct);
        Check((await store.GetServer(owner, ct))!.WorkerHistory[^1].BusyWorkers == 1, "Incorrect active lease count.");
        await store.Heartbeat("other", 2, ttl, ct);
        Check((await store.GetServer("other", ct))!.WorkerHistory[^1].BusyWorkers == 0, "Heartbeat reused another owner bucket.");
        await store.Enqueue(Request(), ct);
        Check(await store.Claim(owner, TimeSpan.FromMilliseconds(1), ct) is not null, "Missing short lease.");
        await Task.Delay(20, ct);
        await store.Heartbeat(owner, 2, ttl, ct);
        Check((await store.GetServer(owner, ct))!.WorkerHistory[^1].BusyWorkers == 1, "Expired lease counted before recovery.");
    }));

    [Test]
    public ValueTask ServerHeartbeatsReportWorkerCapacity(CancellationToken cancellationToken) => new ValueTask(WithStore(async store =>
    {
        await store.Heartbeat("server-one", 12, TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
        await store.Heartbeat("server-two", 4, TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);

        IReadOnlyList<WorkerServerView> servers = await store.ListServers(cancellationToken: cancellationToken);
        Check(servers.Sum(server => server.Workers) == 16, "Total live worker capacity was incorrect");
        Check(await store.GetTotalWorkerCount(cancellationToken: cancellationToken) == 16, "Worker capacity aggregate was incorrect");
        Check((await store.GetServer("server-one", cancellationToken: cancellationToken))?.Workers == 12, "Server worker capacity was not persisted");
    }));

    [Test]
    public ValueTask HeartbeatDoesNotInvalidateDispatchOrNotifyUnchangedCapacity(CancellationToken cancellationToken) => new ValueTask(WithStore(async (store, db, ns) =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<JobChange> feed = store.Watch(timeout.Token).GetAsyncEnumerator(cancellationToken: cancellationToken);
        Check(await feed.MoveNextAsync() && feed.Current.Kind == "Resync", "Initial resync missing");
        await store.Heartbeat("node", 12, TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
        Check(await feed.MoveNextAsync() && feed.Current.Kind == "Servers", "New server notification missing");
        string? revision = await ControlValue(db, ns, "revision");
        Task<bool> next = feed.MoveNextAsync().AsTask();
        await store.Heartbeat("node", 12, TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
        await Task.Delay(100, cancellationToken: cancellationToken);
        Check(!next.IsCompleted, "Unchanged heartbeat triggered a dashboard refresh");
        Check(await ControlValue(db, ns, "revision") == revision, "Heartbeat invalidated job selection");
        await store.Heartbeat("node", 8, TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
        Check(await next && feed.Current.Kind == "Servers", "Capacity change notification missing");
    }));

    [Test]
    public ValueTask ReturningServerKeepsCapacityWhileExpiredPeersAreRemoved(CancellationToken cancellationToken) => new ValueTask(WithStore(async (store, db, ns) =>
    {
        await store.Heartbeat("returning", 8, TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
        await store.Heartbeat("expired", 3, TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
        await SeedRecord(db, ns, "nodes", "returning", new { expiresAt = 0L, workers = 8 });
        await SeedRecord(db, ns, "nodes", "expired", new { expiresAt = 0L, workers = 3 });
        await store.Heartbeat("returning", 12, TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
        Check(await store.GetTotalWorkerCount(cancellationToken: cancellationToken) == 12, "Returning server lost its worker count");
        await using var database = OpenLibrarian(db, ns);
        Check(await (await database.GetContainer("flywheel.nodes", cancellationToken: cancellationToken)).GetItem(DocumentId("expired"), cancellationToken: cancellationToken) is null, "Expired peer capacity was retained");
        Check((await store.ListServers(cancellationToken: cancellationToken)).Count == 1, "Expired peer remained live");
    }));
}
