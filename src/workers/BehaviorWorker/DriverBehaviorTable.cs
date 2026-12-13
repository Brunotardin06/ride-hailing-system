using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.Options;
using RideHailing.Shared.Aws;
using RideHailing.Shared.Contracts;

namespace BehaviorWorker;

/// <summary>
/// Table "DriverBehavior" (PK "driverId", SK "sk", on-demand billing, no secondary indexes).
///
///   driverId = &lt;guid&gt;, sk = "PROFILE"          counters for that driver (offers, accepted, bands, ...)
///   driverId = &lt;guid&gt;, sk = "EVENT#&lt;eventId&gt;"  marker: this event was already counted (idempotency)
///
/// Access pattern: GetItem(driverId, "PROFILE") → the whole profile in one read. The EVENT# items are never
/// read by the application; they only exist for the condition check in the transaction below.
/// </summary>
public sealed class DriverBehaviorTable(IAmazonDynamoDB dynamo, IOptions<BehaviorOptions> options, ILogger<DriverBehaviorTable> logger)
{
    public const string TableName = DriverBehaviorSchema.TableName;
    public const string ProfileSk = DriverBehaviorSchema.ProfileSk;

    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.Value.TimeZone);

    /// <summary>Create the table if it does not exist (idempotent). Retries while DynamoDB is starting.</summary>
    public async Task EnsureTableAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                try
                {
                    await dynamo.DescribeTableAsync(TableName, ct);
                    logger.LogInformation("DynamoDB table {Table} exists", TableName);
                }
                catch (ResourceNotFoundException)
                {
                    await dynamo.CreateTableAsync(new CreateTableRequest
                    {
                        TableName = TableName,
                        AttributeDefinitions =
                        [
                            new AttributeDefinition("driverId", ScalarAttributeType.S),
                            new AttributeDefinition("sk", ScalarAttributeType.S),
                        ],
                        KeySchema =
                        [
                            new KeySchemaElement("driverId", KeyType.HASH),
                            new KeySchemaElement("sk", KeyType.RANGE),
                        ],
                        BillingMode = BillingMode.PAY_PER_REQUEST, // on-demand: no capacity to plan
                    }, ct);
                    logger.LogInformation("Created DynamoDB table {Table}", TableName);
                }
                await WaitUntilActiveAsync(ct);
                return;
            }
            catch (ResourceInUseException) { await WaitUntilActiveAsync(ct); return; } // created meanwhile by another replica
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("DynamoDB not reachable (attempt {Attempt}): {Message}. Retrying in 3s", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
    }

    private async Task WaitUntilActiveAsync(CancellationToken ct)
    {
        while ((await dynamo.DescribeTableAsync(TableName, ct)).Table.TableStatus != TableStatus.ACTIVE)
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
    }

    /// <summary>
    /// ONE TransactWriteItems call: both writes happen, or neither.
    ///   1. Put EVENT#&lt;eventId&gt; only if it does not exist yet  → a second delivery of the event fails here
    ///   2. Update PROFILE with ADD on the counters               → creates the item/attributes on first use
    /// </summary>
    /// <returns>true = counted; false = duplicate (this event was counted before, nothing changed).</returns>
    public async Task<bool> RecordAsync(Guid eventId, OfferOutcomePayload outcome, CancellationToken ct)
    {
        var driverId = outcome.DriverId.ToString();
        var counters = BehaviorBands.CountersFor(outcome, _zone);

        // ADD #c0 :v0, #c1 :v1, ...  (attribute names via placeholders: they contain characters like '_' only,
        // but placeholders also avoid clashes with DynamoDB reserved words)
        var names = new Dictionary<string, string>();
        var values = new Dictionary<string, AttributeValue>();
        var parts = new List<string>();
        foreach (var (i, (name, amount)) in counters.Index())
        {
            names[$"#c{i}"] = name;
            values[$":v{i}"] = new AttributeValue { N = amount.ToString() };
            parts.Add($"#c{i} :v{i}");
        }

        try
        {
            await dynamo.TransactWriteItemsAsync(new TransactWriteItemsRequest
            {
                TransactItems =
                [
                    new TransactWriteItem
                    {
                        Put = new Put
                        {
                            TableName = TableName,
                            Item = new Dictionary<string, AttributeValue>
                            {
                                ["driverId"] = new() { S = driverId },
                                ["sk"] = new() { S = $"EVENT#{eventId}" },
                                ["processedAt"] = new() { S = DateTimeOffset.UtcNow.ToString("O") },
                            },
                            ConditionExpression = "attribute_not_exists(driverId)",
                        },
                    },
                    new TransactWriteItem
                    {
                        Update = new Update
                        {
                            TableName = TableName,
                            Key = new Dictionary<string, AttributeValue>
                            {
                                ["driverId"] = new() { S = driverId },
                                ["sk"] = new() { S = ProfileSk },
                            },
                            UpdateExpression = "ADD " + string.Join(", ", parts),
                            ExpressionAttributeNames = names,
                            ExpressionAttributeValues = values,
                        },
                    },
                ],
            }, ct);
            return true;
        }
        catch (TransactionCanceledException ex) when (ex.CancellationReasons is [{ Code: "ConditionalCheckFailed" }, ..])
        {
            return false; // the EVENT# marker already exists → duplicate, the profile was not touched
        }
    }
}
