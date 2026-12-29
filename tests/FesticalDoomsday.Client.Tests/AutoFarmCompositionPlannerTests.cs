using FesticalDoomsday.Client.Backend;
using FesticalDoomsday.Client.Models;
using FesticalDoomsday.Client.Services;

namespace FesticalDoomsday.Client.Tests;

public class AutoFarmCompositionPlannerTests
{
    [Fact]
    public void Select_PrefersSiegeAndVehicleStacksWhenTheyCanClearTheNode()
    {
        var siege = FarmCatalog.Troops.First(troop =>
            troop.Type == FarmCatalog.VehicleType && FarmCatalog.LoadOf(troop.Id) > 0);
        var ordinary = FarmCatalog.Troops.First(troop =>
            troop.Type != FarmCatalog.VehicleType && FarmCatalog.LoadOf(troop.Id) > 0);
        var siegeLoad = FarmCatalog.LoadOf(siege.Id);
        var heroes = new[] { new HeroRecord { Id = 9001, Level = 1 } };
        var troops = new[]
        {
            new TroopRecord { Id = siege.Id, Count = 1_000 },
            new TroopRecord { Id = ordinary.Id, Count = 1_000 }
        };

        var composition = AutoFarmCompositionPlanner.Select(
            heroes, troops, new HashSet<ulong>(), new Dictionary<uint, ulong>(),
            maxTroopCount: 1_000, remainingResource: siegeLoad * 100);

        Assert.NotNull(composition);
        Assert.Equal(siege.Id, composition!.TroopId);
        Assert.Equal(1, composition.Troops.Count);
        Assert.Equal(new AutoFarmTroopStack(siege.Id, 100), composition.Troops[0]);
    }

    [Fact]
    public void Select_FillsOnlyTheRemainingLoadWithOtherTroopFamilies()
    {
        var siege = FarmCatalog.Troops.First(troop =>
            troop.Type == FarmCatalog.VehicleType && FarmCatalog.LoadOf(troop.Id) > 0);
        var ordinary = FarmCatalog.Troops.First(troop =>
            troop.Type != FarmCatalog.VehicleType && FarmCatalog.LoadOf(troop.Id) > 0);
        var siegeCount = 100UL;
        var ordinaryCount = 50UL;
        var remainingResource = siegeCount * FarmCatalog.LoadOf(siege.Id) +
                                ordinaryCount * FarmCatalog.LoadOf(ordinary.Id);
        var heroes = new[] { new HeroRecord { Id = 9001, Level = 1 } };
        var troops = new[]
        {
            new TroopRecord { Id = siege.Id, Count = siegeCount },
            new TroopRecord { Id = ordinary.Id, Count = ordinaryCount }
        };

        var composition = AutoFarmCompositionPlanner.Select(
            heroes, troops, new HashSet<ulong>(), new Dictionary<uint, ulong>(),
            maxTroopCount: siegeCount + ordinaryCount, remainingResource: remainingResource);

        Assert.NotNull(composition);
        Assert.Collection(composition!.Troops,
            stack => Assert.Equal(new AutoFarmTroopStack(siege.Id, siegeCount), stack),
            stack => Assert.Equal(new AutoFarmTroopStack(ordinary.Id, ordinaryCount), stack));
        Assert.Equal(siegeCount + ordinaryCount,
            composition.Troops.Aggregate(0UL, (total, stack) => total + stack.Count));
    }
}
