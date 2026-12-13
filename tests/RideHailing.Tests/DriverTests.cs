using DriverService.Models;
using RideHailing.Shared.Hosting;

namespace RideHailing.Tests;

/// <summary>The driver state machine: Offline ⇄ Available → Offered → Busy → Available.</summary>
public class DriverTests
{
    private static Driver AvailableDriver() =>
        Driver.Seed(Guid.NewGuid(), "Lucas", "Toyota Prius", "AB-123-C", 4.8, DriverStatus.Available, DateTimeOffset.UtcNow);

    [Fact]
    public void Offer_then_accept_makes_driver_busy()
    {
        var driver = AvailableDriver();
        var rideId = Guid.NewGuid();

        driver.ReserveFor(rideId);
        driver.ConfirmRide(rideId);

        Assert.Equal(DriverStatus.Busy, driver.Status);
        Assert.Equal(rideId, driver.CurrentRideId);
    }

    [Fact]
    public void A_reserved_driver_cannot_get_a_second_offer()
    {
        var driver = AvailableDriver();
        driver.ReserveFor(Guid.NewGuid());

        Assert.Throws<ConflictException>(() => driver.ReserveFor(Guid.NewGuid()));
    }

    [Fact]
    public void Finishing_a_ride_frees_the_driver_and_counts_it()
    {
        var driver = AvailableDriver();
        var rideId = Guid.NewGuid();
        driver.ReserveFor(rideId);
        driver.ConfirmRide(rideId);

        driver.FinishRide(rideId);
        driver.FinishRide(rideId); // duplicate "ride.completed" event: must not count twice

        Assert.Equal(DriverStatus.Available, driver.Status);
        Assert.Equal(1, driver.CompletedRides);
    }

    [Fact]
    public void Cannot_go_offline_while_busy()
    {
        var driver = AvailableDriver();
        var rideId = Guid.NewGuid();
        driver.ReserveFor(rideId);
        driver.ConfirmRide(rideId);

        Assert.Throws<ConflictException>(() => driver.SetAvailability(false));
    }
}
