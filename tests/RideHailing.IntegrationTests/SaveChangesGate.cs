using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace RideHailing.IntegrationTests;

/// <summary>
/// Test-only EF interceptor: every caller waits at SaveChanges until ALL callers got there. So all of them have
/// already read the driver as Available before anyone writes, and the race on the driver row is guaranteed
/// (without it, the first caller is often finished before the others even start reading).
/// </summary>
internal sealed class SaveChangesGate(int callers) : SaveChangesInterceptor
{
    private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrived;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _arrived) == callers) _allArrived.SetResult();
        await _allArrived.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        return result;
    }
}
