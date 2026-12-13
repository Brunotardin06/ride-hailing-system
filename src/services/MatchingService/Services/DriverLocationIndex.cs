using Microsoft.Extensions.Options;
using RideHailing.Shared.Contracts;
using RideHailing.Shared.Locations;
using StackExchange.Redis;

namespace MatchingService.Services;

/// <summary>A driver near the pickup: distance in metres and when that position was recorded.</summary>
public sealed record NearbyDriver(Guid DriverId, double DistanceMeters, DateTimeOffset RecordedAt);

/// <summary>"Which drivers are near this point?" Positions come from the shared Redis GEO index (LocationWorker).</summary>
public interface IDriverLocationIndex
{
    /// <summary>Drivers with a fresh position within the search radius, nearest first, at most the candidate limit.</summary>
    Task<IReadOnlyList<NearbyDriver>> FindNearestAsync(GeoPoint pickup, CancellationToken ct);
}

/// <summary>"Matching" section of appsettings.json (env: Matching__SearchRadiusMeters, ...).</summary>
public sealed class NearbySearchOptions
{
    /// <summary>GEOSEARCH radius around the pickup.</summary>
    public double SearchRadiusMeters { get; set; } = 10_000;

    /// <summary>At most this many nearest drivers are passed on to DriverService.</summary>
    public int NearbyCandidateLimit { get; set; } = 5;

    /// <summary>Older positions are ignored: the driver probably closed the app.</summary>
    public int LocationMaxAgeSeconds { get; set; } = 120;
}

/// <summary>The rule, kept free of Redis so it can be unit tested.</summary>
public static class NearbyDriverRule
{
    /// <summary>One GEOSEARCH hit plus its timestamp (null = no timestamp stored).</summary>
    public sealed record Hit(Guid DriverId, double DistanceMeters, DateTimeOffset? RecordedAt);

    /// <summary>
    /// Drop positions that are too old (or have no timestamp), then nearest first; ties by driver id so the
    /// order is the same on every replica. At most <paramref name="limit"/> drivers.
    /// </summary>
    public static IReadOnlyList<NearbyDriver> FreshNearestFirst(IEnumerable<Hit> hits, DateTimeOffset now, TimeSpan maxAge, int limit) =>
        hits.Where(h => h.RecordedAt is { } at && now - at < maxAge)
            .OrderBy(h => h.DistanceMeters)
            .ThenBy(h => h.DriverId)
            .Take(limit)
            .Select(h => new NearbyDriver(h.DriverId, h.DistanceMeters, h.RecordedAt!.Value))
            .ToList();
}

/// <summary>
/// GEOSEARCH on "drivers:geo" + the timestamps from "drivers:geo:recorded-at". Read-only: only LocationWorker writes.
/// If Redis is unreachable this returns an empty list, so Matching falls back to the longest-waiting order instead
/// of failing every ride: the position is an optimisation, not a requirement.
/// </summary>
public sealed class RedisDriverLocationIndex(
    IConnectionMultiplexer redis,
    IOptions<NearbySearchOptions> options,
    TimeProvider clock,
    ILogger<RedisDriverLocationIndex> logger) : IDriverLocationIndex
{
    public async Task<IReadOnlyList<NearbyDriver>> FindNearestAsync(GeoPoint pickup, CancellationToken ct)
    {
        var o = options.Value;
        try
        {
            var db = redis.GetDatabase();

            // Ask for more than the limit: stale entries (closed apps) are dropped afterwards and must not
            // push fresh drivers out of the result.
            var results = await db.GeoSearchAsync(DriverGeoIndex.PositionsKey, pickup.Lng, pickup.Lat,
                new GeoSearchCircle(o.SearchRadiusMeters, GeoUnit.Meters), count: o.NearbyCandidateLimit * 4,
                demandClosest: true, order: Order.Ascending, options: GeoRadiusOptions.WithDistance);
            if (results.Length == 0) return [];

            var timestamps = await db.HashGetAsync(DriverGeoIndex.RecordedAtKey, results.Select(r => (RedisValue)r.Member.ToString()).ToArray());

            var hits = results.Select((r, i) => new NearbyDriverRule.Hit(
                Guid.Parse(r.Member.ToString()),
                r.Distance ?? double.MaxValue,
                timestamps[i].TryParse(out long ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null));

            return NearbyDriverRule.FreshNearestFirst(hits, clock.GetUtcNow(), TimeSpan.FromSeconds(o.LocationMaxAgeSeconds), o.NearbyCandidateLimit);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning("Redis location index not available ({Message}); using longest-waiting order", ex.Message);
            return [];
        }
    }
}
