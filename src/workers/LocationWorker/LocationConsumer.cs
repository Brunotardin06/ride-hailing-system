using Confluent.Kafka;
using Microsoft.Extensions.Options;
using RideHailing.Shared.Kafka;
using StackExchange.Redis;

namespace LocationWorker;

/// <summary>
/// Kafka → Redis. Offsets are committed MANUALLY, one message at a time, and only after Redis accepted the
/// write. If the worker crashes before the commit, the message is read again after the restart; the Lua script
/// ignores it if a newer position is already stored, so replaying is harmless (at-least-once, idempotent).
/// </summary>
public sealed class LocationConsumer(
    DriverPositionStore store,
    IOptions<KafkaOptions> options,
    ILogger<LocationConsumer> logger) : BackgroundService
{
    public const string GroupId = "location-worker";

    private long _stored, _ignored, _invalid;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        // Consume() blocks a thread, so the loop gets its own thread.
        Task.Factory.StartNew(() => RunAsync(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private async Task RunAsync(CancellationToken ct)
    {
        await KafkaTopicSetup.EnsureDriverLocationsTopicAsync(options.Value.BootstrapServers, logger, ct);

        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = options.Value.BootstrapServers,
            GroupId = GroupId,
            AutoOffsetReset = AutoOffsetReset.Latest, // brand-new group: start at "now" (old positions are useless)
            EnableAutoCommit = false,                 // we commit ourselves, after the Redis write
        }).Build();

        consumer.Subscribe(KafkaTopics.DriverLocations);
        logger.LogInformation("Consuming Kafka topic {Topic} as group {Group} → Redis", KafkaTopics.DriverLocations, GroupId);
        using var summary = new Timer(_ => LogSummary(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string> result;
            try { result = consumer.Consume(ct); }
            catch (OperationCanceledException) { break; }
            catch (ConsumeException ex)
            {
                logger.LogWarning("Kafka consume error: {Reason}", ex.Error.Reason);
                continue;
            }

            if (LocationValidator.TryParse(result.Message.Value, DateTimeOffset.UtcNow, out var location, out var error))
            {
                try { await WriteUntilStoredAsync(location, ct); }
                catch (OperationCanceledException) { break; } // stopping: do NOT commit, the message is read again
            }
            else
            {
                // A broken event can never succeed, so it is skipped (and committed) instead of blocking the partition.
                Interlocked.Increment(ref _invalid);
                logger.LogWarning("Skipping invalid driver location at {TopicPartitionOffset}: {Error}", result.TopicPartitionOffset, error);
            }

            consumer.Commit(result); // only now: the position is in Redis (or deliberately skipped)
        }

        consumer.Close(); // leave the group cleanly → partitions are reassigned immediately
        LogSummary();
    }

    /// <summary>
    /// Redis down → keep retrying THIS message (back-off up to 5 s) instead of moving on: committing a later offset
    /// would silently drop it. Positions simply wait in Kafka until Redis is back.
    /// </summary>
    private async Task WriteUntilStoredAsync(DriverLocation location, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (await store.TryWriteAsync(location))
                {
                    Interlocked.Increment(ref _stored);
                    logger.LogDebug("Stored {DriverId} at {Lat},{Lng} ({RecordedAt:O})", location.DriverId, location.Lat, location.Lng, location.RecordedAt);
                }
                else
                {
                    Interlocked.Increment(ref _ignored);
                    logger.LogInformation("Ignored older position of {DriverId} ({RecordedAt:O}): a newer one is already stored",
                        location.DriverId, location.RecordedAt);
                }
                return;
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                var delay = TimeSpan.FromMilliseconds(Math.Min(5000, 250 * attempt));
                logger.LogWarning("Redis write failed (attempt {Attempt}): {Message}. Retrying in {Delay} ms", attempt, ex.Message, delay.TotalMilliseconds);
                await Task.Delay(delay, ct);
            }
        }
    }

    private void LogSummary() =>
        logger.LogInformation("Positions so far: {Stored} stored, {Ignored} ignored as older, {Invalid} invalid",
            Interlocked.Read(ref _stored), Interlocked.Read(ref _ignored), Interlocked.Read(ref _invalid));
}
