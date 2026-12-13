using Soenneker.Asyncs.Locks;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

internal sealed class StoreLane(bool renewalOnly = false)
{
    internal readonly AsyncLock Gate = new();
    internal readonly LibrarianSession State = new(renewalOnly);
    internal int Pending;
}
