using MatchingService.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RideHailing.Shared.Aws;

namespace RideHailing.Tests;

/// <summary>Matching strategies: normalisation, smoothing, ordering, and matching without profiles.</summary>
public class MatchingStrategyTests
{
    private const double Radius = 10_000;
    private static readonly Guid RideId = Guid.NewGuid();

    private static DriverCandidate Driver(int id, double? meters) =>
        new(new Guid($"00000000-0000-0000-0000-{id:D12}"), $"Driver {id}", meters);

    private static DriverProfile Profile(long offers, long accepted, string band, long bandOffers, long bandAccepted) => new(new Dictionary<string, long>
    {
        [DriverBehaviorSchema.Counters.Offers] = offers,
        [DriverBehaviorSchema.Counters.Accepted] = accepted,
        [DriverBehaviorSchema.Counters.BandOffers(band)] = bandOffers,
        [DriverBehaviorSchema.Counters.BandAccepted(band)] = bandAccepted,
    });

    private sealed class FakeProfileStore(Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, DriverProfile>>> read) : IDriverProfileStore
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyDictionary<Guid, DriverProfile>> GetProfilesAsync(IReadOnlyCollection<Guid> driverIds, CancellationToken ct)
        {
            Calls++;
            return read(driverIds, ct);
        }

        public static FakeProfileStore With(Dictionary<Guid, DriverProfile> profiles) =>
            new((_, _) => Task.FromResult<IReadOnlyDictionary<Guid, DriverProfile>>(profiles));
    }

    private static WeightedScoreStrategy Weighted(IDriverProfileStore store, ScoreWeights? weights = null, int timeoutMs = 500) =>
        new(store,
            Options.Create(new NearbySearchOptions { SearchRadiusMeters = Radius }),
            Options.Create(new MatchingStrategyOptions { Weights = weights ?? new ScoreWeights(), ProfileReadTimeoutMs = timeoutMs }),
            NullLogger<WeightedScoreStrategy>.Instance);

    // ---- normalisation ----

    [Theory]
    [InlineData(0, 1.0)]            // at the pickup
    [InlineData(2_500, 0.75)]
    [InlineData(5_000, 0.5)]
    [InlineData(10_000, 0.0)]       // at the radius
    [InlineData(15_000, 0.0)]       // beyond the radius: clamped, never negative
    public void Distance_factor_is_linear_inside_the_radius_and_clamped_to_0_1(double meters, double expected) =>
        Assert.Equal(expected, ScoreMath.DistanceFactor(meters, Radius), precision: 10);

    [Fact]
    public void Unknown_distance_or_no_radius_gives_distance_factor_0()
    {
        Assert.Equal(0, ScoreMath.DistanceFactor(null, Radius));
        Assert.Equal(0, ScoreMath.DistanceFactor(100, 0));
    }

    [Fact]
    public void Weighted_score_is_normalised_by_the_sum_of_the_weights()
    {
        var w = new ScoreWeights { Distance = 0.5, Acceptance = 0.25, BandAcceptance = 0.25 };
        var doubled = new ScoreWeights { Distance = 1, Acceptance = 0.5, BandAcceptance = 0.5 };

        Assert.Equal(0.5 * 0.8 + 0.25 * 0.6 + 0.25 * 0.4, ScoreMath.Weighted(0.8, 0.6, 0.4, w), precision: 10);
        Assert.Equal(ScoreMath.Weighted(0.8, 0.6, 0.4, w), ScoreMath.Weighted(0.8, 0.6, 0.4, doubled), precision: 10); // only the ratio matters
        Assert.Equal(1.0, ScoreMath.Weighted(1, 1, 1, doubled), precision: 10);                                         // max stays 1
        Assert.Equal(0.0, ScoreMath.Weighted(0, 0, 0, doubled), precision: 10);
    }

    [Fact]
    public void Negative_or_all_zero_weights_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => new ScoreWeights { Distance = -0.1 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ScoreWeights { Distance = 0, Acceptance = 0, BandAcceptance = 0 }.Validate());
        new ScoreWeights { Distance = 0, Acceptance = 1, BandAcceptance = 0 }.Validate(); // one weight is enough
    }

    // ---- smoothing ----

    [Theory]
    [InlineData(0, 0, 0.5)]               // no history: no opinion
    [InlineData(1, 1, 2.0 / 3)]           // one accept is not 100 %
    [InlineData(0, 1, 1.0 / 3)]           // one reject is not 0 %
    [InlineData(50, 50, 51.0 / 52)]
    [InlineData(0, 50, 1.0 / 52)]
    [InlineData(9, 10, 10.0 / 12)]
    public void Rates_are_smoothed_as_accepted_plus_1_over_offers_plus_2(long accepted, long offers, double expected) =>
        Assert.Equal(expected, ScoreMath.SmoothedRate(accepted, offers), precision: 10);

    [Fact]
    public void Smoothed_rate_stays_strictly_inside_0_1_even_for_inconsistent_counters()
    {
        foreach (var (accepted, offers) in new (long, long)[] { (0, 0), (5, 3), (-1, 4), (3, -2), (1_000_000, 1_000_000) })
        {
            var rate = ScoreMath.SmoothedRate(accepted, offers);
            Assert.InRange(rate, double.Epsilon, 1 - 1e-9);
        }
    }

    // ---- ordering ----

    [Fact]
    public async Task Nearest_strategy_orders_by_distance_and_puts_unknown_distance_last()
    {
        var strategy = new NearestDriverStrategy(Options.Create(new NearbySearchOptions { SearchRadiusMeters = Radius }));

        var ranked = await strategy.RankAsync(RideId, [Driver(1, 3_000), Driver(2, null), Driver(3, 500), Driver(4, 1_200)], CancellationToken.None);

        Assert.Equal([3, 4, 1, 2], ranked.Candidates.Select(c => c.Driver.Id.ToString()[^1] - '0'));
        Assert.Equal("not used", ranked.Profiles);
    }

    [Fact]
    public async Task Weighted_strategy_prefers_a_reliable_driver_a_bit_farther_away_over_a_picky_nearest_one()
    {
        var picky = Driver(1, 600);      // nearest, but rejects most short pickups
        var reliable = Driver(2, 1_400); // a bit farther, accepts almost everything
        var store = FakeProfileStore.With(new()
        {
            [picky.Id] = Profile(offers: 20, accepted: 4, band: "lt1km", bandOffers: 15, bandAccepted: 2),
            [reliable.Id] = Profile(offers: 20, accepted: 19, band: "1to3km", bandOffers: 12, bandAccepted: 12),
        });

        var ranked = await Weighted(store).RankAsync(RideId, [picky, reliable], CancellationToken.None);

        Assert.Equal([reliable.Id, picky.Id], ranked.Candidates.Select(c => c.Driver.Id));
        var top = ranked.Candidates[0];
        Assert.Equal("1to3km", top.Band);
        Assert.Equal(20.0 / 22, top.AcceptanceRate!.Value, precision: 10);      // (19+1)/(20+2)
        Assert.Equal(13.0 / 14, top.BandAcceptanceRate!.Value, precision: 10);  // (12+1)/(12+2): the 1to3km counters
        Assert.Equal(0.5 * 0.86 + 0.25 * (20.0 / 22) + 0.25 * (13.0 / 14), top.Score, precision: 10);
        Assert.Equal(1, store.Calls); // ONE batch read per ride
    }

    [Fact]
    public async Task With_only_the_distance_weight_weighted_gives_the_nearest_order()
    {
        var a = Driver(1, 600);
        var b = Driver(2, 1_400);
        var store = FakeProfileStore.With(new() { [a.Id] = Profile(20, 0, "lt1km", 20, 0), [b.Id] = Profile(20, 20, "1to3km", 20, 20) });

        var ranked = await Weighted(store, new ScoreWeights { Distance = 1, Acceptance = 0, BandAcceptance = 0 })
            .RankAsync(RideId, [b, a], CancellationToken.None);

        Assert.Equal([a.Id, b.Id], ranked.Candidates.Select(c => c.Driver.Id));
    }

    [Fact]
    public void Equal_scores_are_ordered_by_distance_then_by_driver_id()
    {
        var scored = new[]
        {
            new ScoredCandidate(Driver(3, 900), 0.7, 0.91, "lt1km"),
            new ScoredCandidate(Driver(2, 500), 0.7, 0.95, "lt1km"),
            new ScoredCandidate(Driver(1, 900), 0.7, 0.91, "lt1km"),
            new ScoredCandidate(Driver(4, 100), 0.9, 0.99, "lt1km"),
        };

        Assert.Equal([4, 2, 1, 3], ScoreMath.BestFirst(scored).Select(c => c.Driver.Id.ToString()[^1] - '0'));
    }

    // ---- without profiles ----

    [Fact]
    public async Task Drivers_without_a_profile_get_rate_0_5_so_the_distance_decides()
    {
        var store = FakeProfileStore.With([]); // nobody has a profile yet (new drivers)

        var ranked = await Weighted(store).RankAsync(RideId, [Driver(1, 2_000), Driver(2, 700), Driver(3, 4_000)], CancellationToken.None);

        Assert.Equal("dynamodb", ranked.Profiles);
        Assert.Equal([2, 1, 3], ranked.Candidates.Select(c => c.Driver.Id.ToString()[^1] - '0'));
        Assert.All(ranked.Candidates, c => Assert.Equal(0.5, c.AcceptanceRate));
        Assert.All(ranked.Candidates, c => Assert.Equal(0.5, c.BandAcceptanceRate));
    }

    [Fact]
    public async Task DynamoDB_down_falls_back_to_the_distance_only_score()
    {
        var store = new FakeProfileStore((_, _) => throw new HttpRequestException("Connection refused (dynamodb-local:8000)"));

        var ranked = await Weighted(store).RankAsync(RideId, [Driver(1, 2_000), Driver(2, 700)], CancellationToken.None);

        Assert.Equal("unavailable", ranked.Profiles);
        Assert.Equal([2, 1], ranked.Candidates.Select(c => c.Driver.Id.ToString()[^1] - '0'));
        Assert.All(ranked.Candidates, c =>
        {
            Assert.Equal(c.DistanceFactor, c.Score);  // score = distance factor only
            Assert.Null(c.AcceptanceRate);
            Assert.Null(c.BandAcceptanceRate);
        });
    }

    [Fact]
    public async Task A_DynamoDB_that_does_not_answer_in_time_also_falls_back()
    {
        var store = new FakeProfileStore(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; });

        var started = DateTime.UtcNow;
        var ranked = await Weighted(store, timeoutMs: 100).RankAsync(RideId, [Driver(1, 2_000), Driver(2, 700)], CancellationToken.None);

        Assert.Equal("unavailable", ranked.Profiles);
        Assert.Equal([2, 1], ranked.Candidates.Select(c => c.Driver.Id.ToString()[^1] - '0'));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task No_candidates_means_no_profile_read()
    {
        var store = FakeProfileStore.With([]);

        var ranked = await Weighted(store).RankAsync(RideId, [], CancellationToken.None);

        Assert.Empty(ranked.Candidates);
        Assert.Equal(0, store.Calls);
    }
}
