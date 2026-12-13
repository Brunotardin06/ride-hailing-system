// BehaviorWorker: builds a behaviour profile per driver from how they answer offers.
//   In:  Kafka topic "offer-outcomes" (consumer group "behavior-worker"), produced by DriverService via its outbox
//   Out: DynamoDB table "DriverBehavior": one PROFILE item with counters per driver (+ one EVENT# item per
//        handled event, for idempotency). Counters only: rates (acceptance %, ...) are computed when reading.

using BehaviorWorker;
using RideHailing.Shared.Aws;
using RideHailing.Shared.Kafka;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<KafkaOptions>(builder.Configuration.GetSection("Kafka"));
builder.Services.Configure<BehaviorOptions>(builder.Configuration.GetSection("Behavior"));
builder.Services.AddDynamoDb(builder.Configuration); // "AWS" section: ServiceURL / Region / dummy keys for local
builder.Services.AddSingleton<DriverBehaviorTable>();
builder.Services.AddHostedService<OutcomeConsumer>();

builder.Build().Run();
