extern alias matching;

using LocationWorker;
using matching::MatchingService.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RideHailing.Shared.Contracts;
using RideHailing.Shared.Kafka;
using RideHailing.Shared.Locations;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace RideHailing.IntegrationTests;

/// <summary>Redis fixture: one throw-away redis:8-alpine (same image as docker-compose.yml) for the class.</summary>
public sealed class RedisFixture : IAsyncLifetime
{
    private readonly RedisContainer _container = new RedisBuilder("redis:8-alpine").Build();
    public IConnectionMultiplexer Redis { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        Redis = await ConnectionMultiplexer.ConnectAsync(_container.GetConnectionString() + ",allowAdmin=true");
    }

    public async Task DisposeAsync()
    {
        await Redis.DisposeAsync();
        await _container.DisposeAsync();
    }

    public Task FlushAsync() => Redis.GetServer(Redis.GetEndPoints()[0]).FlushAllDatabasesAsync();
}

/// <summary>The worker's Lua script (newest position wins) and Matching's GEOSEARCH, against a real Redis.</summary>
public class DriverGeoIndexTests(RedisFixture fixture) : IClassFixture<RedisFixture>
{
    private static readonly Guid Emma = Guid.Parse("11111111-1111-1111-1111-000000000001");
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow;

    [Fact]
    public async Task Older_event_is_rejected_and_does_not_move_the_driver()
    {
        await fixture.FlushAsync();
        var store = new DriverPositionStore(fixture.Redis);

        Assert.True(await store.TryWriteAsync(new DriverLocation(Emma, 51.4433, 5.4797, T0)));               // Eindhoven Centraal
        Assert.False(await store.TryWriteAsync(new DriverLocation(Emma, 51.4501, 5.3745, T0.AddSeconds(-4)))); // older: Airport
        Assert.False(await store.TryWriteAsync(new DriverLocation(Emma, 51.4501, 5.3745, T0)));               // same time: replay

        var db = fixture.Redis.GetDatabase();
        var position = await db.GeoPositionAsync(DriverGeoIndex.PositionsKey, Emma.ToString());
        Assert.Equal(51.4433, position!.Value.Latitude, precision: 3);                                       // still at the station
        Assert.Equal(T0.ToUnixTimeMilliseconds(), (long)await db.HashGetAsync(DriverGeoIndex.RecordedAtKey, Emma.ToString()));

        Assert.True(await store.TryWriteAsync(new DriverLocation(Emma, 51.4480, 5.4570, T0.AddSeconds(2))));  // newer: Strijp-S
        position = await db.GeoPositionAsync(DriverGeoIndex.PositionsKey, Emma.ToString());
        Assert.Equal(51.4480, position!.Value.Latitude, precision: 3);
    }

    [Fact]
    public async Task Matching_gets_fresh_drivers_nearest_first_from_what_the_worker_wrote()
    {
        await fixture.FlushAsync();
        var store = new DriverPositionStore(fixture.Redis);
        Guid near = Guid.NewGuid(), far = Guid.NewGuid(), stale = Guid.NewGuid(), outside = Guid.NewGuid();
        await store.TryWriteAsync(new DriverLocation(far, 51.4480, 5.4900, T0));             // TU/e, ~1 km
        await store.TryWriteAsync(new DriverLocation(near, 51.4440, 5.4800, T0));            // ~100 m
        await store.TryWriteAsync(new DriverLocation(stale, 51.4434, 5.4797, T0.AddMinutes(-5))); // closest, but old
        await store.TryWriteAsync(new DriverLocation(outside, 52.3676, 4.9041, T0));         // Amsterdam

        var index = new RedisDriverLocationIndex(fixture.Redis,
            Options.Create(new NearbySearchOptions { SearchRadiusMeters = 10_000, NearbyCandidateLimit = 5, LocationMaxAgeSeconds = 120 }),
            TimeProvider.System, NullLogger<RedisDriverLocationIndex>.Instance);

        var result = await index.FindNearestAsync(new GeoPoint(51.4433, 5.4797), CancellationToken.None); // Eindhoven Centraal

        Assert.Equal([near, far], result.Select(r => r.DriverId));
        Assert.True(result[0].DistanceMeters < result[1].DistanceMeters);
    }
}
