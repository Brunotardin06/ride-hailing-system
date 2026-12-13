using Amazon;
using Amazon.DynamoDBv2;
using Amazon.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace RideHailing.Shared.Aws;

/// <summary>
/// "AWS" section of appsettings.json. The same keys work for local development and real AWS:
///
///   Local (DynamoDB Local in Docker):
///     "AWS": { "ServiceURL": "http://localhost:8000", "Region": "eu-west-1", "AccessKey": "local", "SecretKey": "local" }
///     → every call goes to ServiceURL. DynamoDB Local does not check credentials, but the SDK must sign requests,
///       so dummy keys are needed. Region only names the local database (with -sharedDb it is ignored).
///
///   Real AWS:
///     "AWS": { "Region": "eu-west-1" }   (no ServiceURL, no keys)
///     → the regional endpoint, credentials from the default chain (environment, profile, IAM role).
///       Never put real keys in appsettings.json.
///
/// Optional: "MaxErrorRetry" and "TimeoutMs" (per attempt), for callers that must fail fast instead of waiting.
///
/// Environment variables (docker-compose): AWS__ServiceURL, AWS__Region, AWS__AccessKey, AWS__SecretKey.
/// </summary>
public sealed class AwsOptions
{
    public string? ServiceURL { get; set; }
    public string Region { get; set; } = "eu-west-1";
    public string? AccessKey { get; set; }
    public string? SecretKey { get; set; }

    /// <summary>SDK retries per call (null = SDK default). A caller on a hot path (Matching) wants few.</summary>
    public int? MaxErrorRetry { get; set; }

    /// <summary>HTTP timeout per attempt in milliseconds (null = SDK default, 100 s).</summary>
    public int? TimeoutMs { get; set; }
}

public static class AwsServiceCollectionExtensions
{
    /// <summary>Registers one IAmazonDynamoDB client (thread-safe, reuse it) configured from the "AWS" section.</summary>
    public static IServiceCollection AddDynamoDb(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection("AWS").Get<AwsOptions>() ?? new AwsOptions();
        services.AddSingleton(options);
        services.AddSingleton<IAmazonDynamoDB>(_ => CreateDynamoDbClient(options));
        return services;
    }

    public static IAmazonDynamoDB CreateDynamoDbClient(AwsOptions options)
    {
        var config = new AmazonDynamoDBConfig();
        if (!string.IsNullOrEmpty(options.ServiceURL))
        {
            config.ServiceURL = options.ServiceURL;          // local endpoint instead of dynamodb.<region>.amazonaws.com
            config.AuthenticationRegion = options.Region;    // region used to sign the request
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region);
        }
        if (options.MaxErrorRetry is { } retries) config.MaxErrorRetry = retries;
        if (options.TimeoutMs is { } timeout) config.Timeout = TimeSpan.FromMilliseconds(timeout);

        return options is { AccessKey: { Length: > 0 } key, SecretKey: { Length: > 0 } secret }
            ? new AmazonDynamoDBClient(new BasicAWSCredentials(key, secret), config) // local: dummy keys
            : new AmazonDynamoDBClient(config);                                       // AWS: default credential chain
    }
}
