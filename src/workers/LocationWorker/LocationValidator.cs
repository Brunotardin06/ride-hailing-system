using System.Text.Json;
using RideHailing.Shared.Kafka;
using RideHailing.Shared.Messaging;

namespace LocationWorker;

/// <summary>Turns a Kafka message value into a DriverLocation, or explains why it is not usable.</summary>
public static class LocationValidator
{
    // Redis GEO only accepts latitudes up to ±85.05112878 (Web Mercator). A larger one would make GEOADD fail
    // on every retry, so it is rejected here instead.
    private const double MaxLatitude = 85.05112878;

    /// <summary>Allowed clock difference: a position "from the future" beyond this is rejected.</summary>
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(1);

    public static bool TryParse(string? json, DateTimeOffset now, out DriverLocation location, out string error)
    {
        location = null!;
        DriverLocation? parsed;
        try { parsed = json is null ? null : JsonSerializer.Deserialize<DriverLocation>(json, Json.Options); }
        catch (JsonException ex) { error = $"not valid JSON ({ex.Message})"; return false; }

        error = parsed switch
        {
            null => "empty message",
            { DriverId: var id } when id == Guid.Empty => "missing driver id",
            { Lat: var lat } when double.IsNaN(lat) || Math.Abs(lat) > MaxLatitude => $"latitude {parsed.Lat} out of range",
            { Lng: var lng } when double.IsNaN(lng) || Math.Abs(lng) > 180 => $"longitude {parsed.Lng} out of range",
            { RecordedAt: var at } when at == default => "missing timestamp",
            { RecordedAt: var at } when at > now + MaxClockSkew => $"timestamp {parsed.RecordedAt:O} is in the future",
            _ => "",
        };
        if (error != "") return false;

        location = parsed!;
        return true;
    }
}
