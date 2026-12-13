using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace RideHailing.Shared.Kafka;

/// <summary>
/// Kafka producer for EVENTS that must not be lost (used by the outbox dispatcher). Different settings from
/// DriverLocationProducer on purpose:
///   positions → Acks.Leader, losing one is fine (the next comes in 2 s);
///   events    → Acks.All + idempotence: a send counts as done only when the broker stored it, and a retried
///               send is not written twice by the broker. ProduceAsync throws on failure, so the outbox row stays
///               pending and is retried.
/// </summary>
public sealed class KafkaEventProducer(IOptions<KafkaOptions> options) : IDisposable
{
    private readonly IProducer<string, string> _producer = new ProducerBuilder<string, string>(new ProducerConfig
    {
        BootstrapServers = options.Value.BootstrapServers,
        Acks = Acks.All,
        EnableIdempotence = true,
        MessageTimeoutMs = 10_000, // give up (and throw) after 10 s, so the dispatcher can retry later
    }).Build();

    public async Task ProduceAsync(string topic, string key, string value, CancellationToken ct)
    {
        var result = await _producer.ProduceAsync(topic, new Message<string, string> { Key = key, Value = value }, ct);
        if (result.Status != PersistenceStatus.Persisted)
            throw new KafkaException(new Error(ErrorCode.Unknown, $"Message to {topic} not persisted ({result.Status})."));
    }

    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(5));
        _producer.Dispose();
    }
}
