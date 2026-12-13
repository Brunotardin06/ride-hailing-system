using LocationWorker;
using MatchingService.Services;

namespace RideHailing.Tests;

/// <summary>Driver positions: which ones Matching trusts (staleness, order) and which events the worker accepts.</summary>
public class LocationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    private static NearbyDriverRule.Hit Hit(int id, double meters, int secondsAgo) =>
        new(new Guid($"00000000-0000-0000-0000-{id:D12}"), meters, Now.AddSeconds(-secondsAgo));

    [Fact]
    public void Positions_older_than_max_age_or_without_timestamp_are_dropped()
    {
        var hits = new[]
        {
            Hit(1, 300, secondsAgo: 5),
            Hit(2, 100, secondsAgo: 121),                                  // nearest, but the app was closed
            Hit(3, 200, secondsAgo: 120),                                  // exactly max age: too old
            new NearbyDriverRule.Hit(Guid.NewGuid(), 50, RecordedAt: null), // no timestamp stored
        };

        var result = NearbyDriverRule.FreshNearestFirst(hits, Now, MaxAge, limit: 5);

        Assert.Equal([hits[0].DriverId], result.Select(r => r.DriverId));
    }

    [Fact]
    public void Fresh_positions_are_nearest_first_and_limited()
    {
        var hits = new[] { Hit(1, 900, 1), Hit(2, 200, 30), Hit(3, 500, 2), Hit(4, 200, 60) };

        var result = NearbyDriverRule.FreshNearestFirst(hits, Now, MaxAge, limit: 3);

        // 200 m twice: the tie is broken by driver id, so every replica gets the same order.
        Assert.Equal([hits[1].DriverId, hits[3].DriverId, hits[2].DriverId], result.Select(r => r.DriverId));
    }

    [Theory]
    [InlineData("""{"driverId":"11111111-1111-1111-1111-000000000001","lat":51.44,"lng":5.47,"recordedAt":"2026-12-13T11:59:58Z"}""", true)]
    [InlineData("""{"driverId":"00000000-0000-0000-0000-000000000000","lat":51.44,"lng":5.47,"recordedAt":"2026-12-13T11:59:58Z"}""", false)]
    [InlineData("""{"driverId":"11111111-1111-1111-1111-000000000001","lat":89.0,"lng":5.47,"recordedAt":"2026-12-13T11:59:58Z"}""", false)]
    [InlineData("""{"driverId":"11111111-1111-1111-1111-000000000001","lat":51.44,"lng":181,"recordedAt":"2026-12-13T11:59:58Z"}""", false)]
    [InlineData("""{"driverId":"11111111-1111-1111-1111-000000000001","lat":51.44,"lng":5.47}""", false)]
    [InlineData("""{"driverId":"11111111-1111-1111-1111-000000000001","lat":51.44,"lng":5.47,"recordedAt":"2026-12-13T13:00:00Z"}""", false)]
    [InlineData("not json", false)]
    public void Worker_accepts_only_complete_and_plausible_events(string json, bool valid)
    {
        Assert.Equal(valid, LocationValidator.TryParse(json, Now, out _, out _));
    }
}
