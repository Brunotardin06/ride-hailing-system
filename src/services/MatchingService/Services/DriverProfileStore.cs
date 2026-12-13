using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using RideHailing.Shared.Aws;

namespace MatchingService.Services;

/// <summary>
/// A driver's behaviour counters (the PROFILE item written by BehaviorWorker). Only counts are stored; rates are
/// derived here. A counter that was never written reads as 0.
/// </summary>
public sealed record DriverProfile(IReadOnlyDictionary<string, long> Counters)
{
    public static readonly DriverProfile Empty = new(new Dictionary<string, long>());

    public long this[string counter] => Counters.TryGetValue(counter, out var value) ? value : 0;
}

/// <summary>"What do we know about how these drivers answer offers?"</summary>
public interface IDriverProfileStore
{
    /// <summary>
    /// The profiles of these drivers. A driver without a profile (never got an offer) is simply missing from the result.
    /// Throws when the store can't be reached; the caller decides what to do without profiles.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, DriverProfile>> GetProfilesAsync(IReadOnlyCollection<Guid> driverIds, CancellationToken ct);
}

/// <summary>
/// ONE BatchGetItem per ride for all candidates (at most 100 keys per call; Matching asks for ~5). Only if DynamoDB
/// returns UnprocessedKeys (throttling) are those keys asked again, a few times; that doesn't happen on DynamoDB Local.
/// </summary>
public sealed class DynamoDbDriverProfileStore(IAmazonDynamoDB dynamo, ILogger<DynamoDbDriverProfileStore> logger) : IDriverProfileStore
{
    private const int MaxUnprocessedRounds = 3;

    public async Task<IReadOnlyDictionary<Guid, DriverProfile>> GetProfilesAsync(IReadOnlyCollection<Guid> driverIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, DriverProfile>();
        if (driverIds.Count == 0) return result;

        var keys = new KeysAndAttributes
        {
            Keys = driverIds.Distinct().Select(id => new Dictionary<string, AttributeValue>
            {
                [DriverBehaviorSchema.PartitionKey] = new() { S = id.ToString() },
                [DriverBehaviorSchema.SortKey] = new() { S = DriverBehaviorSchema.ProfileSk },
            }).ToList(),
            ConsistentRead = false, // eventually consistent is fine for statistics (and half the cost)
        };

        var request = new Dictionary<string, KeysAndAttributes> { [DriverBehaviorSchema.TableName] = keys };
        for (var round = 0; request.Count > 0; round++)
        {
            if (round > MaxUnprocessedRounds)
            {
                logger.LogWarning("DynamoDB left {Count} profile key(s) unprocessed; scoring those drivers without a profile",
                    request.Values.Sum(k => k.Keys.Count));
                break;
            }
            if (round > 0) await Task.Delay(TimeSpan.FromMilliseconds(50 * round), ct);

            var response = await dynamo.BatchGetItemAsync(new BatchGetItemRequest { RequestItems = request }, ct);
            foreach (var item in response.Responses.GetValueOrDefault(DriverBehaviorSchema.TableName) ?? [])
            {
                if (!Guid.TryParse(item[DriverBehaviorSchema.PartitionKey].S, out var driverId)) continue;
                var counters = item
                    .Where(a => a.Value.N is not null && long.TryParse(a.Value.N, out _))
                    .ToDictionary(a => a.Key, a => long.Parse(a.Value.N));
                result[driverId] = new DriverProfile(counters);
            }
            request = response.UnprocessedKeys ?? [];
        }
        return result;
    }
}
