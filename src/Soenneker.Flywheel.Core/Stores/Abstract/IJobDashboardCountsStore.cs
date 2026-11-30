namespace Soenneker.Flywheel.Core.Stores.Abstract;

/// <summary>Reads the job counters shown together on the live dashboard.</summary>
public interface IJobDashboardCountsStore
{
    /// <summary>Counts running, dead-lettered and succeeded jobs and recurring definitions in one snapshot.</summary>
    Task<(long Running, long Failed, long Succeeded, long Recurring)> GetDashboardCounts(CancellationToken cancellationToken = default);
}
