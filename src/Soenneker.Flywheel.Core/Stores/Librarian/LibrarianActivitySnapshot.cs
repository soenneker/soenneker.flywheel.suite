namespace Soenneker.Flywheel.Core.Stores.Librarian;

/// <summary>Counts and sampling documents observed atomically at the supplied queue cutoff.</summary>
public sealed record LibrarianActivitySnapshot(long Pending, long Queued, long Running, bool PruneLive, bool PruneSamples,
    string? Sample, string? Idle, string?[] Revisions);
