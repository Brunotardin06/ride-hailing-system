namespace RideHailing.Shared.Locations;

/// <summary>
/// The shared index of driver positions in Redis ("redis-geo"). LocationWorker WRITES it (from Kafka
/// "driver-locations"), MatchingService READS it. Every Matching replica sees every driver, unlike the old
/// in-memory cache, which only held the drivers on the Kafka partitions assigned to that replica.
/// </summary>
public static class DriverGeoIndex
{
    /// <summary>GEO set: member = driverId, position = last accepted lng/lat. Queried with GEOSEARCH.</summary>
    public const string PositionsKey = "drivers:geo";

    /// <summary>Hash: driverId → RecordedAt (unix ms) of the position stored in <see cref="PositionsKey"/>.</summary>
    public const string RecordedAtKey = "drivers:geo:recorded-at";
}

/// <summary>"Redis" section of appsettings.json (env: Redis__ConnectionString).</summary>
public sealed class RedisOptions
{
    public string ConnectionString { get; set; } = "localhost:6379";
}
