using Amazon.Runtime;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using RideHailing.Shared.Contracts;
using RideHailing.Shared.Kafka;
using RideHailing.Shared.Messaging;
using System.Text.Json;

namespace BehaviorWorker;

/// <summary>
/// Kafka "offer-outcomes" → DynamoDB. Manual offset commits, one message at a time, only after DynamoDB answered:
///   counted   → commit
///   duplicate → commit (the transaction's condition said: already counted)
///   invalid   → log, commit (can never succeed, must not block the partition)
///   DynamoDB unreachable / throttled → retry THIS message, do not commit, do not move on
/// </summary>
public sealed class OutcomeConsumer(DriverBehaviorTable table, IOptions<KafkaOptions> options, ILogger<OutcomeConsumer> logger)
    : BackgroundService
{
    public const string GroupId = "behavior-worker";

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Factory.StartNew(() => RunAsync(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private async Task RunAsync(CancellationToken ct)
    {
        await table.EnsureTableAsync(ct);
        await KafkaTopicSetup.EnsureTopicAsync(options.Value.BootstrapServers, KafkaTopics.OfferOutcomes, KafkaTopics.OfferOutcomePartitions, logger, ct);

        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = options.Value.BootstrapServers,
            GroupId = GroupId,
            AutoOffsetReset = AutoOffsetReset.Earliest, // new group: count every outcome still in the topic
            EnableAutoCommit = false,                   // committed by hand, after DynamoDB
        }).Build();

        consumer.Subscribe(KafkaTopics.OfferOutcomes);
        logger.LogInformation("Consuming Kafka topic {Topic} as group {Group} → DynamoDB {Table}",
            KafkaTopics.OfferOutcomes, GroupId, DriverBehaviorTable.TableName);

        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string> result;
            try { result = consumer.Consume(ct); }
            catch (OperationCanceledException) { break; }
            catch (ConsumeException ex) { logger.LogWarning("Kafka consume error: {Reason}", ex.Error.Reason); continue; }

            if (TryParse(result.Message.Value, out var eventId, out var outcome, out var error))
            {
                try { await RecordUntilDoneAsync(eventId, outcome, result.TopicPartitionOffset, ct); }
                catch (OperationCanceledException) { break; } // stopping: no commit, the message is read again
            }
            else
            {
                logger.LogWarning("Skipping invalid offer outcome at {TopicPartitionOffset}: {Error}", result.TopicPartitionOffset, error);
            }

            consumer.Commit(result);
        }

        consumer.Close();
    }

    private async Task RecordUntilDoneAsync(Guid eventId, OfferOutcomePayload outcome, TopicPartitionOffset at, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (await table.RecordAsync(eventId, outcome, ct))
                    logger.LogInformation("Counted {Outcome} of offer {OfferId} for driver {DriverId} (event {EventId}, {At})",
                        outcome.Outcome, outcome.OfferId, outcome.DriverId, eventId, at);
                else
                    logger.LogInformation("Duplicate event {EventId} ({Outcome} of offer {OfferId}, {At}): already counted, skipping",
                        eventId, outcome.Outcome, outcome.OfferId, at);
                return;
            }
            catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or HttpRequestException)
            {
                var delay = TimeSpan.FromMilliseconds(Math.Min(5000, 500 * attempt));
                logger.LogWarning("DynamoDB write failed (attempt {Attempt}): {Message}. Retrying in {Delay} ms", attempt, ex.Message, delay.TotalMilliseconds);
                await Task.Delay(delay, ct);
            }
        }
    }

    /// <summary>Envelope + payload, with the checks the profile relies on.</summary>
    internal static bool TryParse(string? json, out Guid eventId, out OfferOutcomePayload outcome, out string error)
    {
        eventId = Guid.Empty;
        outcome = null!;
        try
        {
            var envelope = json is null ? null : JsonSerializer.Deserialize<MessageEnvelope>(json, Json.Options);
            if (envelope is null || envelope.EventId == Guid.Empty) { error = "missing envelope or event id"; return false; }
            if (envelope.EventType != EventTypes.DriverOfferOutcome) { error = $"unexpected event type {envelope.EventType}"; return false; }

            var payload = envelope.PayloadAs<OfferOutcomePayload>();
            error = payload switch
            {
                { DriverId: var d } when d == Guid.Empty => "missing driver id",
                { OfferId: var o } when o == Guid.Empty => "missing offer id",
                { Outcome: var x } when !Enum.IsDefined(x) => $"unknown outcome {payload.Outcome}",
                { OfferedAt: var t } when t == default => "missing offered time",
                _ => "",
            };
            if (error != "") return false;

            eventId = envelope.EventId;
            outcome = payload;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            error = $"not a valid event ({ex.Message})";
            return false;
        }
    }
}
