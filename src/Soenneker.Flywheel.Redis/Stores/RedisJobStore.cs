using Microsoft.Extensions.DependencyInjection;
using Soenneker.Flywheel.Communication.Responses;
using Soenneker.Flywheel.Core.Stores.Librarian;
using Soenneker.Librarian.Redis;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Abstractions.Transactions;
using Soenneker.Redis.Client.Abstract;
using StackExchange.Redis;
using Soenneker.Flywheel.Core.Options;

namespace Soenneker.Flywheel.Redis;

public sealed class RedisJobStore : LibrarianJobStore
{
    private readonly RedisStoreReader? _reader;
    private Action<string, string, string, string?[]>? _seedClaim;

    protected override ValueTask<(int Pending, bool? Ordered, string?[] Revisions, string[]? Head, long? Timestamp)?> ReadTimedClaimSnapshot(string[] controlIds, CancellationToken token) =>
        _reader is null ? base.ReadTimedClaimSnapshot(controlIds, token) : _reader.Read(controlIds, token, LastClaimMethod, LastClaimPolicyId, _seedClaim ??= SeedClaimDocuments);

    protected override ValueTask<LibrarianActivitySnapshot?> ReadActivitySnapshot(string queuedThrough, long liveThrough,
        string? sampleId, string? idleId, string[] controls, CancellationToken token) =>
        _reader!.Activity(queuedThrough, liveThrough, sampleId, idleId, controls, token);

    protected override ValueTask<long?> ReadCount(string container, string? path, object? minimum, object? maximum, CancellationToken token) =>
        _reader!.Count(container, path, minimum, maximum, token);

    protected override bool UsesAtomicCounters => _reader is not null;

    protected override ValueTask<bool> ExecuteCounterBatch(LibrarianBatch batch, IReadOnlyList<(long Timestamp, int State)> increments,
        CancellationToken token) => _reader!.CommitCounters(batch, increments, HistoryRetention, token);

    protected override ValueTask<bool> ReadAtomicCounters(bool live, long first, long last, Dictionary<long, JobHistoryPoint> points,
        CancellationToken token) => _reader!.ReadCounters(live, first, last, points, token);

    // Install hot indexes while the namespace is empty. Otherwise the first maintenance
    // pass can compete with every lease renewal while trying to backfill the same rows.
    protected override async ValueTask InitializeIndexes(CancellationToken token)
    {
        if (_reader is null) return;
        RedisLibrarianDatabase database = _reader.Database;
        var jobs = await database.GetContainer("flywheel.jobs", token).ConfigureAwait(false);
        var running = await database.GetContainer("flywheel.running", token).ConfigureAwait(false);
        var dispatch = await database.GetContainer("flywheel.dispatch", token).ConfigureAwait(false);
        await Task.WhenAll(
            jobs.EnsureIndex("value.state", token).AsTask(),
            jobs.EnsureIndex("value.targetNodeId", token).AsTask(),
            jobs.EnsureIndex("completedAt", token).AsTask(),
            running.EnsureIndex("value.leaseUntil", token).AsTask(),
            dispatch.EnsureIndex("value.order", token).AsTask(),
            dispatch.EnsureIndex("value.name", token).AsTask()).ConfigureAwait(false);
    }

    protected override bool SupportsConcurrentRenewals => _reader is not null;
    protected override bool SupportsDocumentSnapshots => _reader is not null;
    protected override ValueTask<bool> ExecuteBatch(LibrarianBatch batch, CancellationToken token) =>
        _reader is null ? base.ExecuteBatch(batch, token) : _reader.Commit(batch, token);
    protected override ValueTask<string?> ReadControl(ILibrarianContainer control, string id, CancellationToken token) =>
        _reader is not null ? _reader.Control(id, token) : base.ReadControl(control, id, token);
    protected override ValueTask<string?[]> ReadControls(ILibrarianContainer control, string[] ids, CancellationToken token) =>
        _reader is not null ? _reader.Controls(ids, token) : base.ReadControls(control, ids, token);
    protected override ValueTask<string?[]?> ReadChangedFeed(ILibrarianContainer control, string[] keys, string? tip,
        bool previouslyChanged, CancellationToken token) =>
        previouslyChanged && _reader is not null ? _reader.ChangedFeed(keys, tip, token)
            : base.ReadChangedFeed(control, keys, tip, previouslyChanged, token);
    protected override ValueTask<(bool Complete, (long Running, long Failed, long Succeeded, long Recurring) Result)> ProbeDashboardCounts(CancellationToken token) =>
        _reader!.DashboardCounts(token);
    protected override bool SupportsIndexedRowGuards => _reader is not null;

    protected override void ObserveClaimHeadDepth(int depth) => _reader?.SetHeadDepth(depth);
    protected override void ObserveScheduledDocument(string documentId) => _reader?.RememberScheduled(documentId);
    protected override ValueTask<string?[]?> ReadGuardedClaimDocuments(string[] containers, string[] ids,
        string? dispatchRevision, CancellationToken token) => _reader!.ClaimDocuments(containers, ids, dispatchRevision, token);

    protected override ValueTask<string?[]> ReadDocuments(string[] containers, string[] ids, CancellationToken token) =>
        _reader!.Documents(containers, ids, token);

    protected override ValueTask<(string?[] Values, long? Timestamp)> ReadTimedDocuments(string[] containers, string[] ids, CancellationToken token) =>
        _reader!.TimedDocuments(containers, ids, token);

    protected override ValueTask<(string?[] Values, long? Timestamp)> ReadRenewalDocuments(string id, CancellationToken token) =>
        _reader!.Renewal(id, token);

    protected override ValueTask<bool> IsMaintenanceEmpty(CancellationToken token) => _reader!.IsMaintenanceEmpty(token);

    protected override ValueTask<(bool Prune, int? Busy)> ReadHeartbeatSample(string node, long now, long nodesThrough,
        CancellationToken token) => _reader is null ? base.ReadHeartbeatSample(node, now, nodesThrough, token)
            : _reader.HeartbeatSample(node, now, nodesThrough, token);

    protected override bool SupportsMaintenanceSnapshot => _reader is not null;

    protected override async ValueTask<(bool Recovery, bool Schedules, bool Prune)?> ReadMaintenanceSnapshot(long now,
        long completedThrough, long historyThrough, long liveThrough, long nodesThrough,
        string instanceOffsetId, string retentionOffsetId, string retiredScheduleId, CancellationToken token) =>
        await _reader!.Maintenance(now, completedThrough, historyThrough, liveThrough, nodesThrough,
            instanceOffsetId, retentionOffsetId, retiredScheduleId, token).ConfigureAwait(false);

    protected override ValueTask<(bool Method, bool Partition)?> ReadConcurrencyLimits(string method, int? methodLimit,
        string? partition, int? partitionLimit, long now, CancellationToken token) =>
        _reader is null ? base.ReadConcurrencyLimits(method, methodLimit, partition, partitionLimit, now, token)
            : _reader.Limits(method, methodLimit, partition, partitionLimit, now, token);

    public override bool IsTransientFailure(Exception error) => error is RedisConnectionException || base.IsTransientFailure(error);

    protected override bool UseServerQueries => true;

    [ActivatorUtilitiesConstructor]
    public RedisJobStore(IRedisClient client, FlywheelRedisOptions options, FlywheelOptions? runtimeOptions = null) : this(
        async ct =>
            (await client.Get(options.ConnectionString, ct).ConfigureAwait(false)).GetDatabase(options.Database),
        runtimeOptions?.GetStorageName(options.Namespace) ?? options.Namespace, options.HistoryRetention,
        options.RetainCompletedJobs, options.KeyPrefix, runtimeOptions?.GetStorageOperationTimeout())
    {
    }

    public RedisJobStore(Func<CancellationToken, Task<IDatabase>> database, string storageNamespace,
        TimeSpan? historyRetention = null, bool retainCompletedJobs = true, string keyPrefix = "flywheel",
        TimeSpan? operationTimeout = null) : this(
        new RedisStoreReader(storageNamespace, keyPrefix, ct => new ValueTask<IDatabase>(database(ct))),
        historyRetention, retainCompletedJobs, operationTimeout)
    {
    }

    private RedisJobStore(RedisStoreReader claims, TimeSpan? historyRetention, bool retainCompletedJobs, TimeSpan? operationTimeout)
        : this(claims.Database, claims, historyRetention, retainCompletedJobs, operationTimeout) { }

    internal RedisJobStore(RedisLibrarianDatabase database, RedisStoreReader claims, FlywheelRedisOptions options, FlywheelOptions? runtimeOptions)
        : this(database, claims, options.HistoryRetention, options.RetainCompletedJobs, runtimeOptions?.GetStorageOperationTimeout(), ownsDatabase: false) { }

    private RedisJobStore(RedisLibrarianDatabase database, RedisStoreReader claims, TimeSpan? historyRetention, bool retainCompletedJobs, TimeSpan? operationTimeout,
        bool ownsDatabase = true) : base(database,
        historyRetention, retainCompletedJobs, ownsDatabase: ownsDatabase,
        clock: async ct => (await database.GetServerTime(ct).ConfigureAwait(false)).ToUnixTimeMilliseconds(), operationTimeout: operationTimeout)
    {
        _reader = claims.ReadsFrom(database) ? claims : null;
    }
}
