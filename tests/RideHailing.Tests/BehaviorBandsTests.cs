using BehaviorWorker;
using RideHailing.Shared.Contracts;

namespace RideHailing.Tests;

/// <summary>Bands and counters of the driver behaviour profile (BehaviorWorker).</summary>
public class BehaviorBandsTests
{
    private static readonly TimeZoneInfo Amsterdam = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData(0.0, "lt1km")]
    [InlineData(999.9, "lt1km")]
    [InlineData(1000.0, "1to3km")]   // bounds: lower inclusive, upper exclusive
    [InlineData(2999.0, "1to3km")]
    [InlineData(3000.0, "3to5km")]
    [InlineData(5000.0, "gte5km")]
    [InlineData(25000.0, "gte5km")]
    public void Pickup_distance_band(double? meters, string band) =>
        Assert.Equal(band, BehaviorBands.PickupDistanceBand(meters));

    [Theory]
    [InlineData("2026-12-13T04:59:00Z", "night")]      // 05:59 in Amsterdam (winter, UTC+1)
    [InlineData("2026-12-13T05:00:00Z", "morning")]    // 06:00
    [InlineData("2026-12-13T10:59:00Z", "morning")]    // 11:59
    [InlineData("2026-12-13T11:00:00Z", "afternoon")]  // 12:00
    [InlineData("2026-12-13T17:00:00Z", "evening")]    // 18:00
    [InlineData("2026-12-13T22:59:00Z", "evening")]    // 23:59
    [InlineData("2026-12-13T23:00:00Z", "night")]      // 00:00 the next day
    [InlineData("2026-07-01T04:30:00Z", "morning")]    // 06:30 in summer (UTC+2): would be night in UTC
    public void Time_of_day_band_uses_local_time(string utc, string band) =>
        Assert.Equal(band, BehaviorBands.TimeOfDayBand(DateTimeOffset.Parse(utc), Amsterdam));

    [Fact]
    public void Accepted_outcome_adds_totals_bands_and_ride_distance()
    {
        var outcome = new OfferOutcomePayload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), OfferOutcome.Accepted,
            PickupDistanceMeters: 750, RideDistanceMeters: 1734.6,
            OfferedAt: DateTimeOffset.Parse("2026-12-13T18:30:00Z"), AnsweredAt: DateTimeOffset.Parse("2026-12-13T18:30:12Z"));

        var counters = BehaviorBands.CountersFor(outcome, Amsterdam);

        Assert.Equal(new Dictionary<string, long>
        {
            ["offers"] = 1, ["accepted"] = 1,
            ["pickup_lt1km_offers"] = 1, ["pickup_lt1km_accepted"] = 1,
            ["tod_evening_offers"] = 1, ["tod_evening_accepted"] = 1,
            ["accepted_ride_m_sum"] = 1735, ["accepted_ride_m_count"] = 1,
        }, counters);
    }

    [Fact]
    public void Rejected_or_expired_outcome_has_no_ride_distance_and_unknown_pickup_band()
    {
        var outcome = new OfferOutcomePayload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), OfferOutcome.Expired,
            PickupDistanceMeters: null, RideDistanceMeters: 4200,
            OfferedAt: DateTimeOffset.Parse("2026-12-13T02:00:00Z"), AnsweredAt: DateTimeOffset.Parse("2026-12-13T02:00:30Z"));

        var counters = BehaviorBands.CountersFor(outcome, Amsterdam);

        Assert.Equal(["offers", "expired", "pickup_unknown_offers", "pickup_unknown_expired", "tod_night_offers", "tod_night_expired"],
            counters.Keys);
        Assert.All(counters.Values, v => Assert.Equal(1, v));
    }
}
