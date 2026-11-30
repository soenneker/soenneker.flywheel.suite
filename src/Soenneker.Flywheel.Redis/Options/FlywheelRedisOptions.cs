namespace Soenneker.Flywheel.Redis;

/// <summary>All keys share a Redis Cluster hash slot. Use a dedicated namespace and a persistence-enabled Redis deployment.</summary>
public sealed class FlywheelRedisOptions
{
    /// <summary>Returns the physical Redis prefix for the storage layout used by this build.</summary>
    public static string StoragePrefix(string keyPrefix)
    {
#if LIBRARIAN_REDIS_HASH_BATCHES
        return keyPrefix + ".v6";
#else
        return keyPrefix;
#endif
    }
    /// <summary>Redis connection string used by the storage provider.</summary>
    public string ConnectionString { get; set; } = "localhost:6379";
    /// <summary>Prefix isolating this host's Redis data from other Flywheel deployments.</summary>
    public string Namespace { get; set; } = "default";
    /// <summary>Top-level Redis key prefix used for Flywheel storage.</summary>
    public string KeyPrefix { get; set; } = "flywheel";
    /// <summary>Zero-based Redis database index.</summary>
    public int Database { get; set; }
    /// <summary>Amount of aggregate job activity to retain for dashboard graphs.</summary>
    public TimeSpan HistoryRetention { get; set; } = TimeSpan.FromDays(1);
    /// <summary>Whether terminal job records and their logs are retained for the history retention period.</summary>
    public bool RetainCompletedJobs { get; set; } = true;
}
