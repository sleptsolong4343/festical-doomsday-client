using FesticalDoomsday.Client.Backend;

namespace FesticalDoomsday.Client.Tests;

public class FleetTransportPoolTests
{
    [Fact]
    public void CaravansClaimFullLoadsUntilTheTotalIsGone()
    {
        var pool = new FleetTransportPool([3_000_000UL, 0UL]);

        Assert.Equal(1_200_000UL, pool.Claim(0, 1_200_000));
        Assert.Equal(1_200_000UL, pool.Claim(0, 1_200_000));
        Assert.Equal(600_000UL, pool.Claim(0, 1_200_000));
        Assert.Equal(0UL, pool.Claim(0, 1_200_000));
        Assert.False(pool.IsDrained([0, 1]));

        pool.Confirm(0, 1_200_000);
        pool.Confirm(0, 1_200_000);
        pool.Confirm(0, 600_000);

        Assert.True(pool.IsDrained([0, 1]));
        Assert.Equal(new[] { 3_000_000UL, 0UL }, pool.Sent);
    }

    [Fact]
    public void AnUndeliveredClaimReturnsForTheOtherAccounts()
    {
        var pool = new FleetTransportPool([1_000UL]);
        var claim = pool.Claim(0, 5_000);
        Assert.False(pool.HasLeft(0));

        pool.Release(0, claim);

        Assert.True(pool.HasLeft(0));
        Assert.False(pool.IsDrained([0]));
        Assert.Equal(1_000UL, pool.Claim(0, 5_000));
    }
}
