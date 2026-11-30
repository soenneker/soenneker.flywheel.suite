using Soenneker.Flywheel.Communication.Responses;

namespace Soenneker.Flywheel.Core.Stores.Abstract;

/// <summary>Reads live worker servers and their currently leased jobs for diagnostics.</summary>
public interface IServerStore
{
    /// <summary>Lists live servers and their currently leased jobs, ordered by heartbeat expiration.</summary>
    Task<IReadOnlyList<WorkerServerView>> ListServers(int count = 200, CancellationToken cancellationToken = default);

    /// <summary>Returns a live server, its currently leased jobs, and five minutes of heartbeat worker history, or null after its heartbeat expires.</summary>
    Task<WorkerServerView?> GetServer(string node, CancellationToken cancellationToken = default);

    /// <summary>Counts servers with unexpired heartbeats. Built-in providers count the complete index.</summary>
    async Task<int> GetServerCount(CancellationToken cancellationToken = default) =>
        (await ListServers(200, cancellationToken)).Count;

    /// <summary>Returns the active worker capacity reported by all servers with unexpired heartbeats.</summary>
    Task<int> GetTotalWorkerCount(CancellationToken cancellationToken = default);

    /// <summary>Returns the number of live servers and their combined worker capacity.</summary>
    async Task<(int Servers, int Workers)> GetServerCapacity(CancellationToken cancellationToken = default)
    {
        int workers = await GetTotalWorkerCount(cancellationToken);
        return (await GetServerCount(cancellationToken), workers);
    }
}
