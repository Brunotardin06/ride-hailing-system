namespace RideHailing.Shared.Contracts;

/// <summary>How a driver answered an offer. Cancelled offers (ride cancelled by the passenger) are not outcomes.</summary>
public enum OfferOutcome { Accepted, Rejected, Expired }

/// <summary>
/// Payload of "driver.offer-outcome" on Kafka topic "offer-outcomes" (key = driverId), inside the usual
/// MessageEnvelope (EventId = idempotency key for consumers). Produced by DriverService, consumed by BehaviorWorker.
/// </summary>
/// <param name="PickupDistanceMeters">Driver → pickup when the offer was made; null if the driver's position was unknown.</param>
/// <param name="RideDistanceMeters">Pickup → destination (straight line); null if the trip has no coordinates.</param>
public sealed record OfferOutcomePayload(
    Guid OfferId,
    Guid DriverId,
    Guid RideId,
    OfferOutcome Outcome,
    double? PickupDistanceMeters,
    double? RideDistanceMeters,
    DateTimeOffset OfferedAt,
    DateTimeOffset AnsweredAt);
