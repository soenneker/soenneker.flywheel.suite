using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Communication.Responses;
using Soenneker.Flywheel.Core.Stores.Abstract;

namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore : IJobQueueCountStore, IJobDashboardCountsStore
{
    private static readonly string[] DashboardCountControls = ["format", "flywheel.jobs", "flywheel.schedules"];

    protected virtual ValueTask<(bool Complete, (long Running, long Failed, long Succeeded, long Recurring) Result)> ProbeDashboardCounts(CancellationToken token) =>
        new((false, default));

    public Task<(long Running, long Failed, long Succeeded, long Recurring)> GetDashboardCounts(CancellationToken cancellationToken = default) =>
        Mutate<(long, long, long, long)>(cancellationToken, async _ => (await _jobs.Count("state", JobState.Running.Value),
            await _jobs.Count("state", JobState.DeadLettered.Value), await _jobs.Count("state", JobState.Succeeded.Value), await _schedules.CountAll()),
            lane: _readers, controlIds: DashboardCountControls, needsTime: false, probe: SupportsDocumentSnapshots ? ProbeDashboardCounts : null);

    public Task<JobQueueCounts> GetQueueCounts(CancellationToken cancellationToken = default) =>
        Mutate(cancellationToken, async now =>
        {
            long pending = await _jobs.Count("state", JobState.Scheduled.Value);
            long queued = await _jobs.CountRange("scheduledOrder", minimum: "", maximum: ScheduledUpperBound(now));
            return new JobQueueCounts(queued, pending - queued);
        }, lane: _readers, probe: SupportsDocumentSnapshots ? ProbeCounts : null);

    private async ValueTask<(bool Complete, JobQueueCounts Result)> ProbeCounts(CancellationToken token)
    {
        long now = await _clock(token);
        var counts = await ReadActivitySnapshot(ScheduledUpperBound(now), LiveThrough(now), null, null, FormatId, token);
        return counts is null ? default : (true, new JobQueueCounts(counts.Queued, counts.Pending - counts.Queued));
    }
}
