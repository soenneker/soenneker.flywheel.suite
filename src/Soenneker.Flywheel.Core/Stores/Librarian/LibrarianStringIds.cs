using Soenneker.Hashing.Sha256;
using Soenneker.Utils.Json;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

// Only the deterministic hash of the serialized key is shared. Document reads stay local to each attempt.
internal sealed class LibrarianStringIds
{
    private static readonly Sha256HashingUtil Hash = new();
    private readonly Tuple<string, string>?[] _slots = new Tuple<string, string>?[512];

    internal string Get(string key)
    {
        int slot = StringComparer.Ordinal.GetHashCode(key) & (_slots.Length - 1);
        var entry = Volatile.Read(ref _slots[slot]);
        if (entry is not null && entry.Item1 == key) return entry.Item2;

        string id = Hash.Hash(JsonUtil.Serialize(key, LibraryJsonContext.Get<string>())!);
        if (key.Length <= 200)
            Volatile.Write(ref _slots[slot], Tuple.Create(key, id));
        return id;
    }
}
