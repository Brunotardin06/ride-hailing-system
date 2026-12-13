using DriverService.Grpc;
using DriverService.Models;
using DriverService.Services;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RideHailing.Grpc.Drivers;
using RideHailing.Grpc.Rides;
using RideHailing.Shared.Outbox;
using Xunit.Abstractions;

namespace RideHailing.IntegrationTests;

/// <summary>
/// CreateOffer under concurrency, against a real PostgreSQL. This is what several MatchingService replicas do
/// to DriverService at the same time. Goes through the real gRPC service class (DriversGrpcService), so the
/// DbUpdateException → FAILED_PRECONDITION mapping is tested too.
/// </summary>
public class CreateOfferConcurrencyTests(PostgresFixture postgres, ITestOutputHelper output) : IClassFixture<PostgresFixture>
{
    private const int Callers = 20;
    private static readonly Guid Emma = Guid.Parse("11111111-1111-1111-1111-000000000001");
    private static readonly Guid Lucas = Guid.Parse("11111111-1111-1111-1111-000000000002");

    [Fact]
    public async Task Same_driver_offered_by_many_parallel_callers_is_reserved_exactly_once()
    {
        var connectionString = await postgres.CreateDriverDatabaseAsync();

        // 20 different rides, all trying to get Emma at the same moment (all read her as Available, then all write).
        var results = await RunInParallelAsync(connectionString, i => Request(requestKey: $"{Guid.NewGuid()}:1", driverId: Emma));

        Assert.Single(results, r => r.Reply is not null);
        Assert.All(results.Where(r => r.Reply is null), r =>
        {
            Assert.Equal(StatusCode.FailedPrecondition, r.Error!.StatusCode);
            Assert.Equal("Driver was reserved concurrently.", r.Error.Status.Detail); // lost on the xmin check
        });

        await using var db = PostgresFixture.CreateContext(connectionString);
        var emma = await db.Drivers.SingleAsync(d => d.Id == Emma);
        Assert.Equal(DriverStatus.Offered, emma.Status);
        Assert.Equal(1, await db.Offers.CountAsync(o => o.DriverId == Emma));
        Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync()); // one ride.offer-created, not 20
    }

    [Fact]
    public async Task Same_request_key_from_many_parallel_callers_creates_one_offer()
    {
        var connectionString = await postgres.CreateDriverDatabaseAsync();
        var requestKey = $"{Guid.NewGuid()}:1";

        // The same ride.requested handled twice at once (redelivery on another Matching replica). The replicas may
        // pick different drivers (each has its own location cache), so half ask for Emma and half for Lucas.
        var results = await RunInParallelAsync(connectionString, i => Request(requestKey, driverId: i % 2 == 0 ? Emma : Lucas));

        Assert.Contains(results, r => r.Reply is not null);
        Assert.Single(results.Where(r => r.Reply is not null).Select(r => r.Reply!.OfferId).Distinct()); // every success = the same offer
        Assert.All(results.Where(r => r.Reply is null), r => Assert.Equal(StatusCode.FailedPrecondition, r.Error!.StatusCode));

        await using var db = PostgresFixture.CreateContext(connectionString);
        Assert.Equal(1, await db.Offers.CountAsync(o => o.RequestKey == requestKey));
        Assert.Equal(1, await db.Drivers.CountAsync(d => d.Status == DriverStatus.Offered)); // the other driver stays Available
        Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync());

        // A later redelivery (any replica) finds the offer instead of failing the ride.
        var service = CreateService(PostgresFixture.CreateContext(connectionString));
        var found = await service.FindOffer(new FindOfferRequest { RequestKey = requestKey }, new TestServerCallContext());
        Assert.True(found.Found);
        Assert.Equal(results.First(r => r.Reply is not null).Reply!.OfferId, found.OfferId);
    }

    private sealed record Result(CreateOfferReply? Reply, RpcException? Error);

    /// <summary>Starts all callers, each with its own DbContext (= its own connection), and releases them together.</summary>
    private async Task<Result[]> RunInParallelAsync(string connectionString, Func<int, CreateOfferRequest> request)
    {
        var gate = new SaveChangesGate(Callers);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, Callers).Select(i => Task.Run(async () =>
        {
            await using var db = PostgresFixture.CreateContext(connectionString, gate);
            await db.Database.OpenConnectionAsync(); // connect before the start signal, so the calls really overlap
            var service = CreateService(db);
            await start.Task;
            try { return new Result(await service.CreateOffer(request(i), new TestServerCallContext()), null); }
            catch (RpcException ex) { return new Result(null, ex); }
        })).ToArray();

        start.SetResult();
        var results = await Task.WhenAll(tasks);

        // How the losers lost. With the gate, everyone read the driver as Available, so every loser must be
        // "Driver was reserved concurrently": the xmin check (or the unique RequestKey) rejected its write.
        foreach (var group in results.GroupBy(r => r.Reply is not null ? "OK" : $"{r.Error!.StatusCode}: {r.Error.Status.Detail}"))
            output.WriteLine($"{group.Count(),3} x {group.Key}");
        return results;
    }

    private static DriversGrpcService CreateService(DriverService.Data.DriverDbContext db)
    {
        // CreateOffer never calls RideService; the client only satisfies the constructor.
        var rides = new Rides.RidesClient(GrpcChannel.ForAddress("http://localhost:1"));
        var config = new ConfigurationBuilder().Build();
        var offers = new OfferService(db, rides, config, NullLogger<OfferService>.Instance);
        return new DriversGrpcService(new DriverAvailabilityQuery(db), offers);
    }

    private static CreateOfferRequest Request(string requestKey, Guid driverId) => new()
    {
        RequestKey = requestKey,
        RideId = requestKey.Split(':')[0],
        CorrelationId = Guid.NewGuid().ToString(),
        DriverId = driverId.ToString(),
        PassengerId = Guid.NewGuid().ToString(),
        PassengerName = "Test passenger",
        Pickup = "Eindhoven Centraal",
        Destination = "Strijp-S",
        Attempt = 1,
    };
}
