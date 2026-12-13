using RideHailing.Shared.Hosting;
using RideService.Models;

namespace RideHailing.Tests;

/// <summary>The ride state machine: Requested → Assigned → InProgress → Completed (+ Cancelled / NoDriverAvailable).</summary>
public class RideTests
{
    private static readonly Guid Passenger = Guid.NewGuid();
    private static readonly Guid DriverId = Guid.NewGuid();

    private static Ride NewRide() => Ride.Request(Passenger, "Anna", "Eindhoven Centraal", "Strijp-S");

    private static Ride AssignedRide()
    {
        var ride = NewRide();
        ride.AssignDriver(DriverId, "Lucas", "Toyota Prius", "AB-123-C");
        return ride;
    }

    [Fact]
    public void New_ride_starts_as_requested()
    {
        var ride = NewRide();

        Assert.Equal(RideStatus.Requested, ride.Status);
        Assert.True(ride.IsActive);
        Assert.NotEqual(Guid.Empty, ride.CorrelationId);
    }

    [Fact]
    public void Happy_path_ends_completed()
    {
        var ride = AssignedRide();
        ride.Start(DriverId);
        ride.Complete(DriverId);

        Assert.Equal(RideStatus.Completed, ride.Status);
        Assert.False(ride.IsActive);
        Assert.NotNull(ride.CompletedAt);
    }

    [Fact]
    public void Cannot_complete_a_ride_that_has_not_started()
    {
        var ride = AssignedRide();

        Assert.Throws<ConflictException>(() => ride.Complete(DriverId));
    }

    [Fact]
    public void Only_the_assigned_driver_can_start_the_ride()
    {
        var ride = AssignedRide();

        Assert.Throws<ForbiddenException>(() => ride.Start(Guid.NewGuid()));
    }

    [Fact]
    public void Only_the_passenger_can_cancel()
    {
        var ride = NewRide();

        Assert.Throws<ForbiddenException>(() => ride.Cancel(Guid.NewGuid(), "changed my mind"));
    }

    [Fact]
    public void Cannot_cancel_a_ride_in_progress()
    {
        var ride = AssignedRide();
        ride.Start(DriverId);

        Assert.Throws<ConflictException>(() => ride.Cancel(Passenger, "too late"));
    }
}
