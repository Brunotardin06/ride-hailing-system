// MatchingService — Port 5003 (health only). Stateless: no database, no REST API for the frontend.
// Input:  RabbitMQ queue "matching-service" (ride.requested, driver.rejected-ride), driver positions from Redis
//         ("redis-geo", written by LocationWorker from Kafka). Matching no longer reads Kafka itself.
// Choice: Matching:Strategy = Nearest (baseline) | Weighted (distance + driver acceptance profiles from DynamoDB).
// Output: gRPC calls to DriverService (lookup + create offer) and ride.matching-failed on RabbitMQ.

using MatchingService.Messaging;
using MatchingService.Services;
using RideHailing.Grpc.Drivers;
using Microsoft.Extensions.Options;
using RideHailing.Shared.Aws;
using RideHailing.Shared.Hosting;
using RideHailing.Shared.Locations;
using RideHailing.Shared.Messaging;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHealthChecks();

builder.Services.AddScoped<MatchingWorkflow>();
builder.Services.AddSingleton<ProcessedMessageCache>(); // singleton: the memory must outlive one message

// gRPC client → DriverService:5012. Generated from DriverService/Protos/drivers.proto (see MatchingService.csproj).
builder.Services.AddGrpcClient<Drivers.DriversClient>(o => o.Address = new Uri(builder.Configuration["ServiceUrls:DriverServiceGrpc"]!));
builder.Services.AddTransient<DriverDirectory>();
builder.Services.AddTransient<OfferClient>();

// Driver positions: shared Redis GEO index (same data for every replica). One multiplexer per process;
// AbortOnConnectFail=false: start even if Redis is down (matching then falls back to longest-waiting order).
builder.Services.Configure<NearbySearchOptions>(builder.Configuration.GetSection("Matching"));
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var options = ConfigurationOptions.Parse(builder.Configuration["Redis:ConnectionString"] ?? new RedisOptions().ConnectionString);
    options.AbortOnConnectFail = false;
    return ConnectionMultiplexer.Connect(options);
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IDriverLocationIndex, RedisDriverLocationIndex>();

// Strategy: puts the candidates of one ride in order. Chosen once at startup from configuration.
builder.Services.Configure<MatchingStrategyOptions>(builder.Configuration.GetSection("Matching"));
builder.Services.AddDynamoDb(builder.Configuration);                          // DriverBehavior profiles (read only)
builder.Services.AddSingleton<IDriverProfileStore, DynamoDbDriverProfileStore>();
builder.Services.AddSingleton<NearestDriverStrategy>();
builder.Services.AddSingleton<WeightedScoreStrategy>();
builder.Services.AddSingleton<IMatchingStrategy>(sp =>
{
    var options = sp.GetRequiredService<IOptions<MatchingStrategyOptions>>().Value;
    IMatchingStrategy strategy = options.Strategy.Trim().ToLowerInvariant() switch
    {
        "nearest" => sp.GetRequiredService<NearestDriverStrategy>(),
        "weighted" => sp.GetRequiredService<WeightedScoreStrategy>(),
        _ => throw new InvalidOperationException($"Unknown Matching:Strategy \"{options.Strategy}\" (use Nearest or Weighted)."),
    };
    options.Weights.Validate();
    var w = options.Weights;
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("MatchingService").LogInformation(
        "Matching strategy: {Strategy} (weights distance={W1}, acceptance={W2}, bandAcceptance={W3})", strategy.Name, w.Distance, w.Acceptance, w.BandAcceptance);
    return strategy;
});

builder.Services.AddRabbitMq(builder.Configuration, MatchingWorkflow.Source);
builder.Services.AddRabbitMqConsumer<MatchingMessageHandler>(RabbitMqTopology.Queues.MatchingService);

var app = builder.Build();
_ = app.Services.GetRequiredService<IMatchingStrategy>(); // fail at startup on a bad strategy name or weights

app.MapHealthChecks("/health");

app.Run();
