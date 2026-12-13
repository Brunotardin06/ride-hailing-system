// LocationWorker: keeps the shared Redis index of driver positions up to date.
//   In:  Kafka topic "driver-locations" (consumer group "location-worker"), produced by RealtimeService
//   Out: Redis "drivers:geo" (GEO set) + "drivers:geo:recorded-at" (timestamps), read by MatchingService
// It can run as several replicas: the group spreads the partitions over them, and the Lua script makes every
// write "newest position wins", so the order in which replicas write does not matter.

using LocationWorker;
using RideHailing.Shared.Kafka;
using RideHailing.Shared.Locations;
using StackExchange.Redis;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<KafkaOptions>(builder.Configuration.GetSection("Kafka"));
builder.Services.Configure<RedisOptions>(builder.Configuration.GetSection("Redis"));

// One multiplexer per process (thread-safe, reconnects by itself). AbortOnConnectFail=false: start even if
// Redis is not up yet; writes then fail and are retried by the consumer until Redis answers.
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var options = ConfigurationOptions.Parse(builder.Configuration["Redis:ConnectionString"] ?? new RedisOptions().ConnectionString);
    options.AbortOnConnectFail = false;
    return ConnectionMultiplexer.Connect(options);
});
builder.Services.AddSingleton<DriverPositionStore>();
builder.Services.AddHostedService<LocationConsumer>();

builder.Build().Run();
