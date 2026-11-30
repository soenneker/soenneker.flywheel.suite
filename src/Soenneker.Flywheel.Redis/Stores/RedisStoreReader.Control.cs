using StackExchange.Redis;
using Soenneker.Librarian.Abstractions.Transactions;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader
{
#if LIBRARIAN_REDIS_HASH_BATCHES
    internal static bool PackedControl => true;
    private const string FormatField = "FORMAT";
    private Func<LibrarianBatch, CancellationToken, ValueTask<bool>>? _commit;
    internal ValueTask<bool> Commit(LibrarianBatch batch, CancellationToken token) =>
        (_commit ??= Database.CreateHashBatchExecutor("flywheel.control"))(batch, token);
#else
    internal static bool PackedControl => false;
    private const string FormatField = "json";
    internal ValueTask<bool> Commit(LibrarianBatch batch, CancellationToken token) => Database.Execute(batch, token);
#endif
    private RedisKey ControlKey(string id) => PackedControl ? PackedKey : _prefix + "flywheel.control:document:" + id.ToUpperInvariant();
    private string PackedKey => _packedKey ??= _prefix + "flywheel.control:fields";
    private string? _packedKey;
    private static RedisValue ControlField(string id) => PackedControl ? id.ToUpperInvariant() : "json";

    internal async ValueTask<string?> Control(string id, CancellationToken token)
    {
        IDatabase store = await database(token).ConfigureAwait(false);
        return (string?)await store.HashGetAsync(PackedKey, ControlField(id)).WaitAsync(token).ConfigureAwait(false);
    }

    internal async ValueTask<string?[]> Controls(string[] ids, CancellationToken token)
    {
        IDatabase store = await database(token).ConfigureAwait(false);
        var values = await store.HashGetAsync(PackedKey, Array.ConvertAll(ids, ControlField)).WaitAsync(token).ConfigureAwait(false);
        return Array.ConvertAll(values, static value => (string?)value);
    }
}
