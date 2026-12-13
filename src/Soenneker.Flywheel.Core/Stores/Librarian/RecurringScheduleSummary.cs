namespace Soenneker.Flywheel.Core.Stores.Librarian;

// Read directly into properties to avoid buffering constructor arguments for every schedule.
internal sealed class RecurringScheduleSummary
{
    public RecurringJobMetadata Job { get; set; } = null!;
    public long Interval { get; set; }
    public long? DueAt { get; set; }
    public string? Cron { get; set; }
    public string TimeZoneId { get; set; } = "UTC";
    public bool IncludeSeconds { get; set; }
    public string? LastExecutionId { get; set; }
    public string? LastExecutionStatus { get; set; }
    public bool Enabled { get; set; } = true;
    public long Revision { get; set; }
    public bool CoalesceOccurrences { get; set; }
    public long CoalescedOccurrences { get; set; }
}
