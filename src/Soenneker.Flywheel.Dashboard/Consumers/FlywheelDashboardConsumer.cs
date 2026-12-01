using Microsoft.Extensions.Logging;
using Soenneker.Blazor.Consumers.Core;
using Soenneker.Dtos.Results.Operation;
using Soenneker.Extensions.HttpResponseMessage;
using Soenneker.Flywheel.Dashboard.Communication.Abstract;
using Soenneker.Flywheel.Dashboard.Consumers.Abstract;
using Soenneker.Flywheel.Communication.Responses;
using Soenneker.Flywheel.Communication.Requests;

namespace Soenneker.Flywheel.Dashboard.Consumers;

public sealed class FlywheelDashboardConsumer(IFlywheelApiClient apiClient, ILogger<FlywheelDashboardConsumer> logger, DashboardNavigationOptions navigation)
    : CoreConsumer(apiClient, logger, navigation.EnginePath == "/" ? "./" : navigation.EnginePath.Trim('/')), IFlywheelDashboardConsumer
{
    public ValueTask<OperationResult<bool>> HasStorageCleanup(CancellationToken cancellationToken = default) =>
        Read<bool>("settings/storage-cleanup", cancellationToken);

    public ValueTask<OperationResult<StartedJob>> QueueStorageCleanup(CancellationToken cancellationToken = default) =>
        Write<StartedJob>("settings/storage-cleanup", null, cancellationToken);

    public ValueTask<OperationResult<List<LogEntry>>> GetLogs(string id, string beforeId, CancellationToken cancellationToken = default) =>
        Read<List<LogEntry>>($"jobs/{Uri.EscapeDataString(id)}/logs?beforeId={Uri.EscapeDataString(beforeId)}", cancellationToken);

    public ValueTask<OperationResult<List<ManualJobView>>> GetManualJobs(CancellationToken cancellationToken = default) =>
        Read<List<ManualJobView>>("jobs/manual", cancellationToken);

    public ValueTask<OperationResult<StartedJob>> RunManual(string id, CancellationToken cancellationToken = default) =>
        Write<StartedJob>($"jobs/manual/{Uri.EscapeDataString(id)}/run", null, cancellationToken);

    public ValueTask<OperationResult<DashboardUser>> GetUser(CancellationToken cancellationToken = default) =>
        Read<DashboardUser>("user", cancellationToken);

    public ValueTask<OperationResult<SearchResult>> Search(string query = "", int offset = 0, int count = 50,
        DateTimeOffset? startAt = null, DateTimeOffset? endAt = null, CancellationToken cancellationToken = default, string? excludedStates = null) =>
        Read<SearchResult>(
            $"jobs/search?q={Uri.EscapeDataString(query)}&offset={offset}&count={count}" + Range(startAt, endAt) + "&excludedStates=" + Uri.EscapeDataString(excludedStates ?? ""),
            cancellationToken);

    public ValueTask<OperationResult<List<JobHistoryPoint>>> GetSearchHistory(string query, DateTimeOffset? startAt = null,
        DateTimeOffset? endAt = null, CancellationToken cancellationToken = default) =>
        Read<List<JobHistoryPoint>>("jobs/history/search?q=" + Uri.EscapeDataString(query) + Range(startAt, endAt), cancellationToken);

    public ValueTask<OperationResult<HistoryOptions>>
        GetHistoryOptions(CancellationToken cancellationToken = default) =>
        Read<HistoryOptions>("jobs/history/options", cancellationToken);

    public ValueTask<OperationResult<List<JobHistoryPoint>>> GetHistory(DateTimeOffset startAt, DateTimeOffset endAt,
        CancellationToken cancellationToken = default) =>
        Read<List<JobHistoryPoint>>("jobs/history?" + Range(startAt, endAt).TrimStart('&'), cancellationToken);

    public ValueTask<OperationResult<ScheduleView>> GetSchedules(CancellationToken cancellationToken = default) =>
        Read<ScheduleView>("jobs/schedules", cancellationToken);

    public ValueTask<OperationResult<JobView>> GetJob(string id, CancellationToken cancellationToken = default) =>
        Read<JobView>($"jobs/{Uri.EscapeDataString(id)}", cancellationToken);

    public ValueTask<OperationResult<List<ServerView>>> GetServers(CancellationToken cancellationToken = default) =>
        Read<List<ServerView>>("servers", cancellationToken);

    public ValueTask<OperationResult<ServerView>> GetServer(string id, CancellationToken cancellationToken = default) =>
        Read<ServerView>($"servers/{Uri.EscapeDataString(id)}", cancellationToken);

    public ValueTask<OperationResult<object>> Login(string username, string password,
        CancellationToken cancellationToken = default) =>
        Write<object>("login", new LoginRequest(username, password), cancellationToken);

    public ValueTask<OperationResult<object>> Logout(CancellationToken cancellationToken = default) =>
        Write<object>("logout", null, cancellationToken);

    public ValueTask<OperationResult<object>> UpdateQueue(string id, Soenneker.Flywheel.Communication.Enums.JobQueueAction action,
        CancellationToken cancellationToken = default)
    {
        string path = action switch
        {
            Soenneker.Flywheel.Communication.Enums.JobQueueAction.MoveToTop => "top",
            Soenneker.Flywheel.Communication.Enums.JobQueueAction.MoveToBottom => "bottom",
            Soenneker.Flywheel.Communication.Enums.JobQueueAction.RunNow => "run-now",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return Write<object>($"jobs/{Uri.EscapeDataString(id)}/queue/{path}", null, cancellationToken);
    }

    public ValueTask<OperationResult<object>> CancelJob(string id, CancellationToken cancellationToken = default) =>
        Write<object>($"jobs/{Uri.EscapeDataString(id)}/cancel", null, cancellationToken);

    public ValueTask<OperationResult<StartedJob>>
        RunRecurring(string id, CancellationToken cancellationToken = default) =>
        Write<StartedJob>($"jobs/schedules/{Uri.EscapeDataString(id)}/run", null, cancellationToken);

    public ValueTask<OperationResult<StartedJob>> RunAgain(string id, CancellationToken cancellationToken = default) =>
        Write<StartedJob>($"jobs/{Uri.EscapeDataString(id)}/run", null, cancellationToken);

    private async ValueTask<OperationResult<T>> Read<T>(string path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await ApiClient.Get(navigation.EngineEndpoint(path), cancellationToken: cancellationToken);
        return await Convert<T>(response, cancellationToken);
    }

    private async ValueTask<OperationResult<T>> Write<T>(string path, object? body, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await ApiClient.Post(navigation.EngineEndpoint(path), body, logResponse: false,
            cancellationToken: cancellationToken);
        return await Convert<T>(response, cancellationToken);
    }

    private static async ValueTask<OperationResult<T>> Convert<T>(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        OperationResult<T> result = await response.ToResult<T>(Soenneker.Flywheel.Communication.FlywheelJsonContext.Get<T>(), cancellationToken: cancellationToken);
        // Cookie challenges and unsupported store operations can have no response body.
        return !response.IsSuccessStatusCode && result.Succeeded
            ? OperationResult.Fail<T>("Dashboard request failed",
                response.ReasonPhrase ?? "The operation could not be completed.", response.StatusCode)
            : result;
    }


    public ValueTask<OperationResult<WorkflowView>> GetWorkflow(string id, CancellationToken cancellationToken = default) =>
        Read<WorkflowView>($"jobs/{Uri.EscapeDataString(id)}/workflow", cancellationToken);
    public ValueTask<OperationResult<ScheduleDefinitionView>> GetScheduleDefinition(string id, CancellationToken cancellationToken = default) =>
        Read<ScheduleDefinitionView>($"jobs/schedules/{Uri.EscapeDataString(id)}/definition", cancellationToken);
    public ValueTask<OperationResult<object>> UpdateSchedule(string id, ScheduleUpdate update, CancellationToken cancellationToken = default) =>
        Write<object>($"jobs/schedules/{Uri.EscapeDataString(id)}/update", update, cancellationToken);
    public ValueTask<OperationResult<object>> SetScheduleEnabled(string id, bool enabled, long revision, CancellationToken cancellationToken = default) =>
        Write<object>($"jobs/schedules/{Uri.EscapeDataString(id)}/enabled/{enabled.ToString().ToLowerInvariant()}?revision={revision}", null, cancellationToken);
    public ValueTask<OperationResult<object>> DeleteSchedule(string id, long revision, CancellationToken cancellationToken = default) =>
        Write<object>($"jobs/schedules/{Uri.EscapeDataString(id)}/delete?revision={revision}", null, cancellationToken);
    public ValueTask<OperationResult<EnqueueRequest>> GetManualDefinition(string id, CancellationToken cancellationToken = default) =>
        Read<EnqueueRequest>($"jobs/manual/{Uri.EscapeDataString(id)}/definition", cancellationToken);
    public ValueTask<OperationResult<object>> UpdateManual(string id, EnqueueRequest update, CancellationToken cancellationToken = default) =>
        Write<object>($"jobs/manual/{Uri.EscapeDataString(id)}/update", update, cancellationToken);
    public ValueTask<OperationResult<object>> DeleteManual(string id, CancellationToken cancellationToken = default) =>
        Write<object>($"jobs/manual/{Uri.EscapeDataString(id)}/delete", null, cancellationToken);

    private static string Range(DateTimeOffset? startAt, DateTimeOffset? endAt) =>
        startAt is { } start && endAt is { } end
            ? $"&startAt={Uri.EscapeDataString(start.ToString("O"))}&endAt={Uri.EscapeDataString(end.ToString("O"))}"
            : "";
}
