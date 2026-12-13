using MatchingService.Services;
using RideHailing.Shared.Contracts;
using RideHailing.Shared.Kafka;
using RideHailing.Shared.Messaging;

namespace RideHailing.Tests;

/// <summary>Helpers behind RabbitMQ (duplicate detection) and Kafka (driver positions, distance).</summary>
public class MessagingTests
{
    [Fact]
    public void Duplicate_event_id_is_detected()
    {
        var cache = new ProcessedMessageCache();
        var eventId = Guid.NewGuid();

        Assert.True(cache.TryMarkProcessed(eventId));
        Assert.False(cache.TryMarkProcessed(eventId));
    }

    [Fact]
    public void Cache_forgets_the_oldest_id_when_full()
    {
        var cache = new ProcessedMessageCache(capacity: 2);
        var first = Guid.NewGuid();
        cache.TryMarkProcessed(first);
        cache.TryMarkProcessed(Guid.NewGuid());
        cache.TryMarkProcessed(Guid.NewGuid());

        Assert.True(cache.TryMarkProcessed(first));
    }

    [Fact]
    public void Location_cache_keeps_the_newest_position()
    {
        var cache = new DriverLocationCache();
        var driverId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        cache.Update(new DriverLocation(driverId, 51.44, 5.47, now));
        cache.Update(new DriverLocation(driverId, 51.00, 5.00, now.AddSeconds(-10))); // late, older message

        Assert.True(cache.TryGet(driverId, out var point));
        Assert.Equal(51.44, point.Lat);
    }

    [Fact]
    public void Location_cache_ignores_old_positions()
    {
        var cache = new DriverLocationCache();
        var driverId = Guid.NewGuid();

        cache.Update(new DriverLocation(driverId, 51.44, 5.47, DateTimeOffset.UtcNow.AddMinutes(-5)));

        Assert.False(cache.TryGet(driverId, out _));
    }

    [Fact]
    public void Distance_between_station_and_strijp_s_is_about_1_7_km()
    {
        Places.TryGet("Eindhoven Centraal", out var station);
        Places.TryGet("Strijp-S", out var strijp);

        var meters = Geo.DistanceMeters(station, strijp);

        Assert.InRange(meters, 1_500, 1_900);
    }
}
