using Microsoft.Extensions.Options;
using RideHailing.Shared.Aws;
using RideHailing.Shared.Contracts;

namespace MatchingService.Services;

/// <summary>
/// "Matching" section of appsettings.json (env: Matching__Strategy, Matching__Weights__Distance, ...).
/// Matching decides PER RIDE: the strategy only puts the candidates of one ride in order. No batching over rides.
/// </summary>
public sealed class MatchingStrategyOptions
{
    /// <summary>"Nearest" (baseline) or "Weighted".</summary>
    public string Strategy { get; set; } = "Nearest";

    public ScoreWeights Weights { get; set; } = new();

    /// <summary>Budget for reading the profiles of one ride. After that: distance-only score.</summary>
    public int ProfileReadTimeoutMs { get; set; } = 500;
}

/// <summary>
/// w1, w2, w3 of the weighted score. Any non-negative numbers; the score is divided by their sum, so it stays in
/// 0..1 and only the ratio between the weights matters.
/// </summary>
public sealed class ScoreWeights
{
    public double Distance { get; set; } = 0.5;         // w1: 1 - pickupDistance / searchRadius
    public double Acceptance { get; set; } = 0.25;      // w2: smoothed acceptance rate overall
    public double BandAcceptance { get; set; } = 0.25;  // w3: smoothed acceptance rate in this pickup-distance band

    public void Validate()
    {
        if (Distance < 0 || Acceptance < 0 || BandAcceptance < 0)
            throw new InvalidOperationException("Matching:Weights:* must not be negative.");
        if (Distance + Acceptance + BandAcceptance <= 0)
            throw new InvalidOperationException("At least one of Matching:Weights:* must be greater than 0.");
    }
}

/// <summary>One candidate with its score and the factors behind it (all logged for the experiment analysis).</summary>
/// <param name="AcceptanceRate">Smoothed overall rate; null when profiles were not used / not available.</param>
/// <param name="BandAcceptanceRate">Smoothed rate in <paramref name="Band"/>; null when not used / not available.</param>
public sealed record ScoredCandidate(
    DriverCandidate Driver,
    double Score,
    double DistanceFactor,
    string Band,
    double? AcceptanceRate = null,
    double? BandAcceptanceRate = null,
    DriverProfile? Profile = null);

/// <param name="Profiles">"not used" (Nearest), "dynamodb", or "unavailable" (DynamoDB down → distance only).</param>
public sealed record RankedCandidates(string Strategy, string Profiles, IReadOnlyList<ScoredCandidate> Candidates);

/// <summary>Puts the available candidates of ONE ride in the order they get offered the ride (best first).</summary>
public interface IMatchingStrategy
{
    string Name { get; }
    Task<RankedCandidates> RankAsync(Guid rideId, IReadOnlyList<DriverCandidate> candidates, CancellationToken ct);
}

/// <summary>The maths of the scores. Pure functions, unit tested.</summary>
public static class ScoreMath
{
    /// <summary>1 at the pickup, 0 at (or beyond) the search radius. Unknown distance → 0 (worst).</summary>
    public static double DistanceFactor(double? meters, double searchRadiusMeters) =>
        meters is not { } m || searchRadiusMeters <= 0 ? 0 : Math.Clamp(1 - m / searchRadiusMeters, 0, 1);

    /// <summary>
    /// (accepted + 1) / (offers + 2): Laplace smoothing. No history → 0.5 (no opinion); 1 of 1 → 0.67, not 1.0;
    /// 50 of 50 → 0.98. A driver isn't judged on one answer. Always strictly between 0 and 1.
    /// </summary>
    public static double SmoothedRate(long accepted, long offers)
    {
        offers = Math.Max(offers, 0);
        accepted = Math.Clamp(accepted, 0, offers);
        return (accepted + 1.0) / (offers + 2.0);
    }

    /// <summary>(w1·f1 + w2·f2 + w3·f3) / (w1 + w2 + w3). Factors in 0..1 → score in 0..1.</summary>
    public static double Weighted(double distanceFactor, double acceptanceRate, double bandAcceptanceRate, ScoreWeights w)
    {
        var sum = w.Distance + w.Acceptance + w.BandAcceptance;
        return sum <= 0 ? distanceFactor
            : (w.Distance * distanceFactor + w.Acceptance * acceptanceRate + w.BandAcceptance * bandAcceptanceRate) / sum;
    }

    /// <summary>Best score first; ties: nearer first, then driver id (same order on every replica).</summary>
    public static IReadOnlyList<ScoredCandidate> BestFirst(IEnumerable<ScoredCandidate> scored) =>
        scored.OrderByDescending(s => s.Score)
            .ThenBy(s => s.Driver.DistanceMeters ?? double.MaxValue)
            .ThenBy(s => s.Driver.Id)
            .ToList();
}

/// <summary>Baseline: nearest first (the behaviour before strategies existed). Score = distance factor.</summary>
public sealed class NearestDriverStrategy(IOptions<NearbySearchOptions> search) : IMatchingStrategy
{
    public const string StrategyName = "Nearest";
    public string Name => StrategyName;

    public Task<RankedCandidates> RankAsync(Guid rideId, IReadOnlyList<DriverCandidate> candidates, CancellationToken ct)
    {
        var radius = search.Value.SearchRadiusMeters;
        var scored = candidates.Select(c =>
        {
            var distance = ScoreMath.DistanceFactor(c.DistanceMeters, radius);
            return new ScoredCandidate(c, distance, distance, DriverBehaviorSchema.PickupDistanceBand(c.DistanceMeters));
        });
        return Task.FromResult(new RankedCandidates(Name, "not used", ScoreMath.BestFirst(scored)));
    }
}

/// <summary>
/// score = w1·(1 − pickupDistance/searchRadius) + w2·acceptanceRate + w3·acceptanceRate(distanceBand), normalised.
/// Rates are smoothed and come from the drivers' DynamoDB profiles (one BatchGetItem per ride).
/// There is no ride category in the domain, so there is no category factor.
/// If DynamoDB can't be read in time, every candidate gets the distance-only score (= Nearest order) and the ride
/// is still matched: the profiles are an optimisation, not a requirement.
/// </summary>
public sealed class WeightedScoreStrategy(
    IDriverProfileStore profiles,
    IOptions<NearbySearchOptions> search,
    IOptions<MatchingStrategyOptions> options,
    ILogger<WeightedScoreStrategy> logger) : IMatchingStrategy
{
    public const string StrategyName = "Weighted";
    public string Name => StrategyName;

    public async Task<RankedCandidates> RankAsync(Guid rideId, IReadOnlyList<DriverCandidate> candidates, CancellationToken ct)
    {
        var radius = search.Value.SearchRadiusMeters;
        var weights = options.Value.Weights;
        if (candidates.Count == 0) return new RankedCandidates(Name, "not needed", []);

        var known = await TryReadProfilesAsync(rideId, candidates, ct);
        var scored = candidates.Select(c =>
        {
            var distance = ScoreMath.DistanceFactor(c.DistanceMeters, radius);
            var band = DriverBehaviorSchema.PickupDistanceBand(c.DistanceMeters);
            if (known is null) return new ScoredCandidate(c, distance, distance, band); // fallback: distance only

            var p = known.GetValueOrDefault(c.Id, DriverProfile.Empty); // no profile yet → both rates 0.5
            var rate = ScoreMath.SmoothedRate(p[DriverBehaviorSchema.Counters.Accepted], p[DriverBehaviorSchema.Counters.Offers]);
            var bandRate = ScoreMath.SmoothedRate(p[DriverBehaviorSchema.Counters.BandAccepted(band)], p[DriverBehaviorSchema.Counters.BandOffers(band)]);
            return new ScoredCandidate(c, ScoreMath.Weighted(distance, rate, bandRate, weights), distance, band, rate, bandRate, p);
        });
        return new RankedCandidates(Name, known is null ? "unavailable" : "dynamodb", ScoreMath.BestFirst(scored));
    }

    private async Task<IReadOnlyDictionary<Guid, DriverProfile>?> TryReadProfilesAsync(Guid rideId, IReadOnlyList<DriverCandidate> candidates, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(options.Value.ProfileReadTimeoutMs));
        try
        {
            return await profiles.GetProfilesAsync(candidates.Select(c => c.Id).ToList(), timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) // not shutting down: DynamoDB is down, slow or the table is missing
        {
            logger.LogWarning("Ride {RideId}: driver profiles unavailable ({Error}: {Message}); scoring on distance only",
                rideId, ex.GetType().Name, ex is OperationCanceledException ? $"no answer within {options.Value.ProfileReadTimeoutMs} ms" : ex.Message);
            return null;
        }
    }
}
