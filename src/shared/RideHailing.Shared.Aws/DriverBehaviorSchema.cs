namespace RideHailing.Shared.Aws;

/// <summary>
/// The DynamoDB table "DriverBehavior", shared by its writer (BehaviorWorker) and its reader (MatchingService),
/// so both agree on the key names, the counter names and the pickup-distance bands.
///
///   driverId = &lt;guid&gt;, sk = "PROFILE"          counters for that driver (offers, accepted, per band, ...)
///   driverId = &lt;guid&gt;, sk = "EVENT#&lt;eventId&gt;"  idempotency marker of the worker, never read
/// </summary>
public static class DriverBehaviorSchema
{
    public const string TableName = "DriverBehavior";
    public const string PartitionKey = "driverId";
    public const string SortKey = "sk";
    public const string ProfileSk = "PROFILE";

    /// <summary>Counter names on the PROFILE item.</summary>
    public static class Counters
    {
        public const string Offers = "offers";
        public const string Accepted = "accepted";
        public static string BandOffers(string band) => $"pickup_{band}_offers";
        public static string BandOutcome(string band, string outcome) => $"pickup_{band}_{outcome}";
        public static string BandAccepted(string band) => BandOutcome(band, "accepted");
    }

    /// <summary>Driver → pickup distance band. Upper bounds exclusive: exactly 1000 m is "1to3km".</summary>
    public static string PickupDistanceBand(double? meters) => meters switch
    {
        null => "unknown",           // driver position was not known when the offer was made
        < 1_000 => "lt1km",
        < 3_000 => "1to3km",
        < 5_000 => "3to5km",
        _ => "gte5km",
    };
}
