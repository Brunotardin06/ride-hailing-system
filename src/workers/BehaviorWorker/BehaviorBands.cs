using RideHailing.Shared.Aws;
using RideHailing.Shared.Contracts;

namespace BehaviorWorker;

/// <summary>"Behavior" section of appsettings.json.</summary>
public sealed class BehaviorOptions
{
    /// <summary>Time zone for the time-of-day bands (IANA id): "evening" means evening where the drivers are.</summary>
    public string TimeZone { get; set; } = "Europe/Amsterdam";
}

/// <summary>
/// The bands and the counters one outcome adds to a driver's profile. Pure functions: unit tested, no DynamoDB.
/// Only COUNTS are stored. Rates are derived when reading, e.g.
///   acceptance rate            = accepted / offers
///   acceptance rate near pickup = pickup_lt1km_accepted / pickup_lt1km_offers
///   average accepted ride      = accepted_ride_m_sum / accepted_ride_m_count
/// Counters can be added safely (ADD is commutative), a stored rate could not be updated without reading it first.
/// </summary>
public static class BehaviorBands
{
    /// <summary>Driver → pickup distance band (defined in the shared schema: Matching reads the same bands).</summary>
    public static string PickupDistanceBand(double? meters) => DriverBehaviorSchema.PickupDistanceBand(meters);

    /// <summary>Time-of-day band of a moment, in the given time zone. Start hour inclusive: 06:00 is "morning".</summary>
    public static string TimeOfDayBand(DateTimeOffset at, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(at, zone).Hour switch
    {
        < 6 => "night",
        < 12 => "morning",
        < 18 => "afternoon",
        _ => "evening",
    };

    /// <summary>
    /// Counter name → amount to ADD to the PROFILE item for one outcome. Every outcome counts in three ways:
    /// in total, in its pickup-distance band and in its time-of-day band (by when the offer was MADE), each as
    /// "offers" plus the outcome itself.
    /// </summary>
    public static IReadOnlyDictionary<string, long> CountersFor(OfferOutcomePayload outcome, TimeZoneInfo zone)
    {
        var result = outcome.Outcome.ToString().ToLowerInvariant(); // accepted | rejected | expired
        var distance = $"pickup_{PickupDistanceBand(outcome.PickupDistanceMeters)}";
        var time = $"tod_{TimeOfDayBand(outcome.OfferedAt, zone)}";

        var counters = new Dictionary<string, long>
        {
            ["offers"] = 1,
            [result] = 1,
            [$"{distance}_offers"] = 1,
            [$"{distance}_{result}"] = 1,
            [$"{time}_offers"] = 1,
            [$"{time}_{result}"] = 1,
        };

        // Sum + count of accepted ride distances (whole metres), so the average can be derived.
        if (outcome is { Outcome: OfferOutcome.Accepted, RideDistanceMeters: { } rideMeters })
        {
            counters["accepted_ride_m_sum"] = (long)Math.Round(rideMeters);
            counters["accepted_ride_m_count"] = 1;
        }
        return counters;
    }
}
