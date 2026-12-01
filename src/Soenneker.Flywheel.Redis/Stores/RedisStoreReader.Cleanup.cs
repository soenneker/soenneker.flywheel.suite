using System.Security.Cryptography;
using System.Text;
using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Flywheel.Redis;

internal sealed partial class RedisStoreReader
{
    internal async Task<long> DeleteRetiredKeys(CancellationToken token)
    {
        IDatabase db = await database(token);
        string tag = ":{" + RedisIndexValue.KeySegment(storageNamespace) + "}:";
        // Only layouts shipped by Flywheel belong here. Future and unknown layouts may be live.
        List<string> prefixes = [RedisIndexValue.KeySegment(keyPrefix) + tag, RedisIndexValue.KeySegment(keyPrefix + ".v6") + tag];
        if (keyPrefix == "flywheel")
        {
            string legacyTag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storageNamespace)));
            prefixes.Add("flywheel:{" + legacyTag + "}:v1:");
        }

        long deleted = 0;
        foreach (string prefix in prefixes)
        {
            token.ThrowIfCancellationRequested();
            var endpoint = await db.IdentifyEndpointAsync(prefix, CommandFlags.DemandMaster).WaitAsync(token)
                ?? throw new InvalidOperationException("Could not locate the Redis primary for retired storage.");
            IServer server = db.Multiplexer.GetServer(endpoint);
            if (!server.Features.Scan) throw new NotSupportedException("Redis SCAN is required for storage cleanup.");
            List<RedisKey> batch = new(128);
            // Scan by provider prefix and verify the literal namespace locally. Some managed
            // Redis proxies do not enumerate tagged keys with a hash-tagged MATCH pattern.
            string pattern = prefix[..prefix.IndexOf(':')] + ":*";
            await foreach (RedisKey key in server.KeysAsync(db.Database, pattern, pageSize: 256).WithCancellation(token))
            {
                token.ThrowIfCancellationRequested();
                if (!key.ToString().StartsWith(prefix, StringComparison.Ordinal)) continue;
                batch.Add(key);
                if (batch.Count < 128) continue;
                deleted += await db.KeyDeleteAsync(batch.ToArray()).WaitAsync(token);
                batch.Clear();
            }
            if (batch.Count > 0) deleted += await db.KeyDeleteAsync(batch.ToArray()).WaitAsync(token);
        }
        return deleted;
    }
}
