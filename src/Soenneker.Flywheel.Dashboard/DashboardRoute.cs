using Soenneker.Flywheel.Communication.Enums;

namespace Soenneker.Flywheel.Dashboard;

internal readonly record struct DashboardRoute(DashboardPage Page, string? Id = null)
{
    public static DashboardRoute Match(string baseRelativePath, string homePath)
    {
        ReadOnlySpan<char> path = baseRelativePath;
        int suffix = path.IndexOfAny('?', '#');
        if (suffix >= 0) path = path[..suffix];
        path = path.TrimEnd('/');
        ReadOnlySpan<char> home = homePath.AsSpan().Trim('/');
        if (path.Equals(home, StringComparison.OrdinalIgnoreCase))
            return new DashboardRoute(DashboardPage.Dashboard);
        if (homePath != "/")
        {
            if (path.Length <= home.Length || path[home.Length] != '/' || !path.StartsWith(home, StringComparison.OrdinalIgnoreCase))
                return new DashboardRoute(DashboardPage.NotFound);
            path = path[(home.Length + 1)..];
        }
        if (path.Equals("signin", StringComparison.OrdinalIgnoreCase))
            return new DashboardRoute(DashboardPage.SignIn);
        if (path.Equals("settings", StringComparison.OrdinalIgnoreCase))
            return new DashboardRoute(DashboardPage.Settings);
        if (TryReadId(path, "jobs/", out string? jobId))
            return new DashboardRoute(DashboardPage.Jobs, jobId);
        if (path.Equals("manual", StringComparison.OrdinalIgnoreCase))
            return new DashboardRoute(DashboardPage.Manual);
        if (path.Equals("recurring", StringComparison.OrdinalIgnoreCase))
            return new DashboardRoute(DashboardPage.Recurring);
        if (path.Equals("scheduled", StringComparison.OrdinalIgnoreCase))
            return new DashboardRoute(DashboardPage.Scheduled);
        if (path.Equals("servers", StringComparison.OrdinalIgnoreCase))
            return new DashboardRoute(DashboardPage.Servers);
        if (TryReadId(path, "servers/", out string? serverId))
            return new DashboardRoute(DashboardPage.ServerDetails, serverId);
        if (TryReadId(path, "recurring/", out string? scheduleId))
            return new DashboardRoute(DashboardPage.Schedule, scheduleId);
        return new DashboardRoute(DashboardPage.NotFound);
    }

    private static bool TryReadId(ReadOnlySpan<char> path, string prefix, out string? id)
    {
        id = null;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        ReadOnlySpan<char> segment = path[prefix.Length..];
        if (segment.Length == 0 || segment.Contains('/'))
            return false;
        id = Uri.UnescapeDataString(segment.ToString());
        return true;
    }
}
