using RideHailing.Grpc.Drivers;

namespace MatchingService.Services;

/// <param name="DistanceMeters">Driver → pickup, when known from the Redis location index.</param>
public sealed record DriverCandidate(Guid Id, string Name, double? DistanceMeters = null);

/// <summary>"Who is available?" — gRPC GetAvailableDrivers on DriverService.</summary>
public class DriverDirectory(Drivers.DriversClient client)
{
    /// <param name="onlyThese">If given (and not empty): only these drivers, e.g. the nearest ones from Redis.</param>
    public async Task<IReadOnlyList<DriverCandidate>> FindAvailableAsync(IEnumerable<Guid> exclude, int max, CancellationToken ct,
        IEnumerable<Guid>? onlyThese = null)
    {
        var request = new GetAvailableDriversRequest { MaxResults = max };
        request.ExcludeDriverIds.AddRange(exclude.Select(id => id.ToString()));
        if (onlyThese is not null) request.CandidateDriverIds.AddRange(onlyThese.Select(id => id.ToString()));

        // Deadline: never wait forever on a synchronous call. Past it, the call fails with DeadlineExceeded.
        var reply = await client.GetAvailableDriversAsync(request, deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
        return reply.Drivers.Select(d => new DriverCandidate(Guid.Parse(d.Id), d.Name)).ToList();
    }
}
