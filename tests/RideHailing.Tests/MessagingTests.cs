using RideHailing.Shared.Contracts;
using RideHailing.Shared.Messaging;

namespace RideHailing.Tests;

/// <summary>Helpers behind RabbitMQ (duplicate detection) and the distance calculation.</summary>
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
    public void Distance_between_station_and_strijp_s_is_about_1_7_km()
    {
        Places.TryGet("Eindhoven Centraal", out var station);
        Places.TryGet("Strijp-S", out var strijp);

        var meters = Geo.DistanceMeters(station, strijp);

        Assert.InRange(meters, 1_500, 1_900);
    }
}
