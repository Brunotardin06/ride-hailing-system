using RideHailing.Shared.Aws;
using RideHailing.Shared.Contracts;
using RideHailing.Shared.Messaging;

namespace MatchingService.Services;

/// <summary>
/// Decides which driver gets each ride. Stateless: everything it needs arrives in the messages
/// (ride data + drivers already tried), so any instance can handle any message.
///
///   ride.requested        → attempt 1: nearest drivers from the shared Redis GEO index, keep the AVAILABLE ones
///                           (gRPC), put them in order with the configured strategy (Nearest | Weighted) and offer
///                           the best one (gRPC); no position known → longest-waiting driver
///   driver.rejected-ride  → next attempt with the next driver, or give up after MaxAttempts
///   no driver left        → publish ride.matching-failed (RideService marks the ride NoDriverAvailable)
///
/// Async in (RabbitMQ: the ride request may wait in the queue if Matching is down),
/// sync out (gRPC: Matching needs the answer now to decide the next step).
/// </summary>
public class MatchingWorkflow(
    DriverDirectory drivers,
    OfferClient offers,
    IDriverLocationIndex locations,
    IMatchingStrategy strategy,
    IMessagePublisher publisher,
    IConfiguration configuration,
    ILogger<MatchingWorkflow> logger)
{
    public const string Source = "matching-service";

    private int MaxAttempts => configuration.GetValue("Matching:MaxAttempts", 3);
    private int CandidatesPerLookup => configuration.GetValue("Matching:CandidatesPerLookup", 5);

    public Task HandleRideRequestedAsync(MessageEnvelope message, CancellationToken ct)
    {
        var ride = message.PayloadAs<RideRequestedPayload>();
        return MatchAsync(message, ride, attempt: 1, exclude: [], ct);
    }

    public async Task HandleDriverRejectedAsync(MessageEnvelope message, CancellationToken ct)
    {
        var rejected = message.PayloadAs<DriverRejectedRidePayload>();
        logger.LogInformation("{Driver} declined ride {RideId} ({Reason})", rejected.DriverName, rejected.RideId, rejected.Reason);

        var nextAttempt = rejected.Attempt + 1;
        if (nextAttempt > MaxAttempts)
        {
            await FailAsync(message, rejected.RideId, $"No driver accepted after {rejected.Attempt} attempts.", rejected.Attempt, ct);
            return;
        }

        // The rejection carries the ride data, so we can rebuild the request without asking RideService.
        var ride = new RideRequestedPayload(rejected.RideId, rejected.PassengerId, rejected.PassengerName,
            rejected.Pickup, rejected.Destination, message.OccurredAt,
            rejected.PickupLat, rejected.PickupLng, rejected.DestinationLat, rejected.DestinationLng);
        await MatchAsync(message, ride, nextAttempt, rejected.ExcludedDriverIds, ct);
    }

    private async Task MatchAsync(MessageEnvelope cause, RideRequestedPayload ride, int attempt, IReadOnlyList<Guid> exclude, CancellationToken ct)
    {
        // Duplicate delivery: with several replicas, a redelivered or retried message can land on a replica whose
        // ProcessedMessageCache never saw it. DriverService remembers every attempt by its RequestKey, so ask it.
        if (await AlreadyOfferedAsync(ride.RideId, attempt, ct)) return;

        // 1. Nearest drivers with a fresh position (Redis), filtered to the available ones (DriverService).
        // 2. The strategy puts them in order (nearest first, or by weighted score); offer in that order.
        var nearest = await NearestAvailableAsync(ride, exclude, attempt, ct);
        var ranked = await strategy.RankAsync(ride.RideId, nearest, ct);
        LogRanking(ride.RideId, attempt, ranked);
        if (await TryOfferAsync(ride, ranked.Candidates, attempt, cause, ct, ranked.Strategy)) return;

        // 3. Fallback, as before: longest-waiting first (no strategy: these drivers have no known distance). Covers pickups without coordinates, drivers whose app sends
        //    no position, nobody within the radius, and nearby drivers that were taken in the meantime.
        var tried = exclude.Concat(nearest.Select(d => d.Id)).ToList();
        var longestWaiting = await drivers.FindAvailableAsync(tried, CandidatesPerLookup, ct);
        logger.LogInformation("Ride {RideId}, attempt {Attempt}: {Count} available driver(s) in longest-waiting order", ride.RideId, attempt, longestWaiting.Count);
        if (await TryOfferAsync(ride, longestWaiting.Select(d => new ScoredCandidate(d, 0, 0, "unknown")).ToList(), attempt, cause, ct, "LongestWaiting")) return;

        // No free driver may also mean: another delivery of this message (another replica) just took the driver for
        // this very attempt. Check again before failing, otherwise the ride would be marked NoDriverAvailable
        // while a driver holds a pending offer for it.
        if (await AlreadyOfferedAsync(ride.RideId, attempt, ct)) return;

        await FailAsync(cause, ride.RideId, "No driver available right now.", attempt, ct);
    }

    private async Task<bool> AlreadyOfferedAsync(Guid rideId, int attempt, CancellationToken ct)
    {
        if (await offers.FindExistingAsync(rideId, attempt, ct) is not { } existing) return false;
        logger.LogInformation("Ride {RideId}, attempt {Attempt} already has offer {OfferId} (driver {DriverId}, {Status}); duplicate delivery, nothing to do",
            rideId, attempt, existing.OfferId, existing.DriverId, existing.Status);
        return true;
    }

    /// <summary>Offer the ride to the first candidate that is still free (one may be taken meanwhile → try the next).</summary>
    private async Task<bool> TryOfferAsync(RideRequestedPayload ride, IReadOnlyList<ScoredCandidate> candidates, int attempt, MessageEnvelope cause,
        CancellationToken ct, string strategyName)
    {
        foreach (var (rank, candidate) in candidates.Index())
        {
            var driver = candidate.Driver;
            if (await offers.TryCreateOfferAsync(ride, driver, attempt, cause.CorrelationId, ct))
            {
                // One parseable line per offer: the experiment analysis joins it with the offer outcome.
                logger.LogInformation("Offered ride {RideId} to {Driver} (attempt {Attempt}) strategy={Strategy} rank={Rank} score={Score:F3} pickupM={PickupMeters:F0} driverId={DriverId}",
                    ride.RideId, driver.Name, attempt, strategyName, rank + 1, candidate.Score, driver.DistanceMeters, driver.Id);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// One line per candidate with every factor and the final score, in a fixed key=value format so the
    /// experiment analysis can parse it from the logs. Rates "-" = not used (Nearest) or not available (fallback).
    /// </summary>
    private void LogRanking(Guid rideId, int attempt, RankedCandidates ranked)
    {
        logger.LogInformation("Ride {RideId}, attempt {Attempt}: strategy={Strategy} profiles={Profiles} candidates={Count}",
            rideId, attempt, ranked.Strategy, ranked.Profiles, ranked.Candidates.Count);
        foreach (var (rank, c) in ranked.Candidates.Index())
        {
            var p = c.Profile;
            logger.LogInformation(
                "  score ride={RideId} attempt={Attempt} strategy={Strategy} rank={Rank} driver={Driver} pickupM={PickupMeters:F0} band={Band} " +
                "fDistance={DistanceFactor:F3} fAcceptance={AcceptanceRate} ({Accepted}/{Offers}) fBand={BandRate} ({BandAccepted}/{BandOffers}) score={Score:F3}",
                rideId, attempt, ranked.Strategy, rank + 1, c.Driver.Name, c.Driver.DistanceMeters, c.Band,
                c.DistanceFactor, c.AcceptanceRate?.ToString("F3") ?? "-", Count(p, DriverBehaviorSchema.Counters.Accepted), Count(p, DriverBehaviorSchema.Counters.Offers),
                c.BandAcceptanceRate?.ToString("F3") ?? "-", Count(p, DriverBehaviorSchema.Counters.BandAccepted(c.Band)), Count(p, DriverBehaviorSchema.Counters.BandOffers(c.Band)),
                c.Score);
        }

        static string Count(DriverProfile? profile, string counter) => profile is null ? "-" : profile[counter].ToString();
    }

    /// <summary>
    /// Nearest available drivers, nearest first. Empty when the pickup has no coordinates (free text) or no driver
    /// with a fresh position is near. Redis knows every driver, whichever Matching replica asks.
    /// </summary>
    private async Task<IReadOnlyList<DriverCandidate>> NearestAvailableAsync(RideRequestedPayload ride, IReadOnlyList<Guid> exclude, int attempt, CancellationToken ct)
    {
        GeoPoint pickup;
        if (ride.PickupLat is { } lat && ride.PickupLng is { } lng) pickup = new GeoPoint(lat, lng); // picked on the map
        else if (!Places.TryGet(ride.Pickup, out pickup))                                            // free text
        {
            logger.LogInformation("Ride {RideId}: pickup \"{Pickup}\" has no coordinates", ride.RideId, ride.Pickup);
            return [];
        }

        var nearby = await locations.FindNearestAsync(pickup, ct);
        if (nearby.Count == 0)
        {
            logger.LogInformation("Ride {RideId}: no driver with a fresh position near {Pickup}", ride.RideId, ride.Pickup);
            return [];
        }

        // Which of the nearest are available (and not tried yet)? DriverService answers in its own order,
        // so put them back in distance order.
        var available = (await drivers.FindAvailableAsync(exclude, nearby.Count, ct, onlyThese: nearby.Select(n => n.DriverId)))
            .ToDictionary(d => d.Id);
        foreach (var n in nearby)
            logger.LogInformation("  nearby {Driver}: {Distance:F1} km from {Pickup}{State}",
                available.TryGetValue(n.DriverId, out var d) ? d.Name : n.DriverId.ToString(), n.DistanceMeters / 1000, ride.Pickup,
                available.ContainsKey(n.DriverId) ? "" : " (not available)");

        var nearest = nearby.Where(n => available.ContainsKey(n.DriverId))
            .Select(n => available[n.DriverId] with { DistanceMeters = n.DistanceMeters })
            .ToList();
        logger.LogInformation("Ride {RideId}, attempt {Attempt}: {Count} available driver(s) nearby", ride.RideId, attempt, nearest.Count);
        return nearest;
    }

    /// <summary>
    /// No database → no outbox: publish directly. If this throws, the consumer does NOT ack the incoming message,
    /// so it is retried and the failure event is published again (at-least-once).
    /// </summary>
    private async Task FailAsync(MessageEnvelope cause, Guid rideId, string reason, int attempts, CancellationToken ct)
    {
        logger.LogWarning("Matching failed for ride {RideId}: {Reason}", rideId, reason);
        await publisher.PublishAsync(MessageEnvelope.Create(EventTypes.RideMatchingFailed, cause.CorrelationId, Source,
            new RideMatchingFailedPayload(rideId, reason, attempts), causationId: cause.EventId), ct);
    }
}
