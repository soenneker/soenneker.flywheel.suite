using Microsoft.Extensions.Logging;
using Soenneker.Flywheel.Core.Services.Abstract;

namespace Soenneker.Flywheel.Redis;

internal sealed class RedisStorageCleanupJob(RedisStoreReader reader, ILogger<RedisStorageCleanupJob> logger) : IRetiredStorageCleanupJob
{
    public string Name => "Flywheel.Redis.CleanRetiredStorage";

    public async Task Invoke(IServiceProvider services, string payload, CancellationToken cancellationToken)
    {
        long deleted = await reader.DeleteRetiredKeys(cancellationToken);
        logger.LogInformation("Deleted {KeyCount} keys from retired Flywheel Redis layouts.", deleted);
    }
}
