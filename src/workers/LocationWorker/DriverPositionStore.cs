using RideHailing.Shared.Kafka;
using RideHailing.Shared.Locations;
using StackExchange.Redis;

namespace LocationWorker;

/// <summary>Writes one position to the Redis GEO index, but only if it is newer than the stored one.</summary>
public sealed class DriverPositionStore(IConnectionMultiplexer redis)
{
    // Runs atomically inside Redis: nothing can happen between the check and the write. Without it, two worker
    // replicas (or a Kafka replay after a rebalance) could overwrite a newer position with an older one.
    //   KEYS[1] = GEO set, KEYS[2] = timestamp hash
    //   ARGV    = driverId, lng, lat, recordedAt (unix ms)
    //   returns 1 = stored, 0 = ignored (not newer than what is stored)
    internal const string NewerOnlyScript = """
        local stored = redis.call('HGET', KEYS[2], ARGV[1])
        if stored and tonumber(stored) >= tonumber(ARGV[4]) then
          return 0
        end
        redis.call('GEOADD', KEYS[1], ARGV[2], ARGV[3], ARGV[1])
        redis.call('HSET', KEYS[2], ARGV[1], ARGV[4])
        return 1
        """;

    private static readonly RedisKey[] Keys = [DriverGeoIndex.PositionsKey, DriverGeoIndex.RecordedAtKey];

    /// <returns>true = stored; false = an equal or newer position was already stored (old or repeated event).</returns>
    public async Task<bool> TryWriteAsync(DriverLocation location)
    {
        var result = await redis.GetDatabase().ScriptEvaluateAsync(NewerOnlyScript, Keys,
        [
            location.DriverId.ToString(),
            location.Lng,                                    // GEOADD takes longitude first
            location.Lat,
            location.RecordedAt.ToUnixTimeMilliseconds(),
        ]);
        return (int)result == 1;
    }
}
