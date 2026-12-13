namespace Soenneker.Flywheel.Core.Stores.Librarian;

// Writers only need the prior link. Keep the raw document for the atomic comparison.
internal sealed class StoreRevisionId
{
    public string Revision { get; set; } = null!;
}
