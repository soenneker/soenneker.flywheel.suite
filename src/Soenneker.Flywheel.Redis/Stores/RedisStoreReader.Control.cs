using StackExchange.Redis;
using Soenneker.Librarian.Abstractions.Transactions;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader
{
    private const string FormatField = "FORMAT";
    private Func<LibrarianBatch, CancellationToken, ValueTask<bool>>? _commit;
    internal ValueTask<bool> Commit(LibrarianBatch batch, CancellationToken token) =>
        (_commit ??= Database.CreateHashBatchExecutor("flywheel.control"))(batch, token);
    private string PackedKey => _packedKey ??= _prefix + "flywheel.control:fields";
    private string? _packedKey;
    private static RedisValue ControlField(string id) => id.ToUpperInvariant();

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
