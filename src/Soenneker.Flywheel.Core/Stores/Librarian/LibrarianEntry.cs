using System.Text.Json.Serialization;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

internal sealed class LibrarianEntry<TKey, TValue>
{
    // Populate reads directly. Only search pagination needs an ordering key back.
    [JsonConstructor]
    public LibrarianEntry() { }

    internal LibrarianEntry(TKey key, TValue value, string? order, string? scheduledOrder, long? completedAt, bool active, string? boardOrder)
    {
        Key = key;
        Value = value;
        Order = order;
        ScheduledOrder = scheduledOrder;
        CompletedAt = completedAt;
        Active = active;
        BoardOrder = boardOrder;
    }

    [JsonPropertyName("key")]
    public TKey Key { get; set; } = default!;

    [JsonPropertyName("value")]
    public TValue Value { get; set; } = default!;

    [JsonPropertyName("order")]
    public string? Order { get; set; }

    // These fields are written for provider indexes and never consumed by Flywheel reads.
    [JsonPropertyName("scheduledOrder")]
    public string? ScheduledOrder { get; }

    [JsonPropertyName("marker")]
    public bool Marker => true;

    [JsonPropertyName("completedAt")]
    public long? CompletedAt { get; }

    [JsonPropertyName("active")]
    public bool Active { get; }

    [JsonPropertyName("boardOrder")]
    public string? BoardOrder { get; }
}
