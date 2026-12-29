using FesticalDoomsday.Client.Backend;
using FesticalDoomsday.Client.Models;
using FesticalDoomsday.Client.Services;

namespace FesticalDoomsday.Client.Tests;

public class FarmPolicyTests
{
    [Theory]
    [InlineData(260u, 120u)]
    [InlineData(120u, 60u)]
    [InlineData(60u, 30u)]
    [InlineData(30u, 15u)]
    [InlineData(15u, 5u)]
    [InlineData(5u, 1u)]
    [InlineData(1u, 0u)]
    public void AutoTrainingBatch_CapacityRejectionShrinksSameTroopBatch(uint current, uint expected) =>
        Assert.Equal(expected, FarmCatalog.ReduceTrainBatchAfterCapacityRejection(current));

    [Fact]
    public void ArmySelection_UsesRemainingStackWithoutMarchCapacityLimit()
    {
        var slots = new[]
        {
            new AutoFarmSlotPayload
            {
                Enabled = true,
                Hero1 = 10,
                TroopId = 100,
                TroopCount = 70
            },
            new AutoFarmSlotPayload
            {
                Enabled = true,
                Hero1 = 11,
                TroopId = 100,
                TroopCount = 30
            }
        };

        Assert.Equal(70UL,
            FarmArmySelectionPolicy.TroopsStillFree(100, slots, 2u, 100, 0));
        Assert.Equal(30UL,
            FarmArmySelectionPolicy.TroopsStillFree(100, slots, 2u, 100, 1));
        Assert.Equal(0UL,
            FarmArmySelectionPolicy.TroopsStillFree(100, slots, 2u, 100, -1));
    }

    [Fact]
    public void NearestFreeNode_RequiresExplicitFreeOccupancyState()
    {
        var unknown = new WorldEntity
        {
            EntityId = 41, Kind = Protocol.CollectEntityKind, X = 1, Y = 1,
            HasPosition = true, RemainingResource = 1_000, IsOccupied = false
        };
        var confirmedFree = new WorldEntity
        {
            EntityId = 42, Kind = Protocol.CollectEntityKind, X = 10, Y = 10,
            HasPosition = true, RemainingResource = 1_000, IsOccupied = false,
            HasOccupancyState = true
        };

        var selected = WorldNodeSelector.NearestFreeNode(
            new[] { unknown, confirmedFree }, 0, 0, _ => true);

        Assert.Equal(42UL, selected?.EntityId);
    }

    [Fact]
    public void FarmNodeCache_UnrelatedUpdatesDoNotRefreshOccupancyEvidence()
    {
        var observedAt = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var refreshedAt = observedAt.AddMinutes(5);
        var cache = new FarmNodeCache();
        cache.InsertOrMerge(new WorldEntity
        {
            EntityId = 41, Kind = Protocol.CollectEntityKind, HasOccupancyState = true,
            IsOccupied = false, HasPosition = true
        }, observedAt);
        cache.InsertOrMerge(new WorldEntity
        {
            EntityId = 41, Kind = Protocol.CollectEntityKind, HasPosition = true,
            X = 20, Y = 20
        }, refreshedAt);

        Assert.True(cache.TryGet(41, out var node));
        Assert.NotNull(node);
        Assert.Equal(refreshedAt, node!.LastSeenUtc);
        Assert.Equal(observedAt, node.OccupancyLastSeenUtc);
    }

    [Fact]
    public void CastleMarchSlots_UnlockAtTheCatalogedCastleLevels()
    {
        Assert.Equal(1u, FarmCatalog.MarchSlots(4, vipBonus: false));
        Assert.Equal(2u, FarmCatalog.MarchSlots(5, vipBonus: false));
    }

    [Fact]
    public void AutoTrainingBatch_UsesTheTightestAffordableResourceLimit()
    {
        var costs = new[]
        {
            new FarmTrainingResourceCost(CityResourceBalances.BaseResourceType, 3, 4),
            new FarmTrainingResourceCost(CityResourceBalances.BaseResourceType, 5, 3)
        };

        var count = FarmCatalog.MaximumAffordableTrainCount(
            costs, new CityResourceBalances(Food: 100, Wood: 0, Steel: 21, Oil: 0));

        Assert.Equal(7u, count);
    }

    [Fact]
    public void AutoTrainingBatch_DoesNotGuessWhenCostsAreMissingOrResourcesAreUnsupported()
    {
        Assert.Null(FarmCatalog.MaximumAffordableTrainCount(
            Array.Empty<FarmTrainingResourceCost>(),
            new CityResourceBalances(Food: 100, Wood: 100, Steel: 100, Oil: 100)));
        Assert.Null(FarmCatalog.MaximumAffordableTrainCount(
            new[] { new FarmTrainingResourceCost(99, 1, 1) },
            new CityResourceBalances(Food: 100, Wood: 100, Steel: 100, Oil: 100)));
    }

    [Fact]
    public void AutoTrainingBatch_ReturnsZeroWhenPricedButUnaffordable()
    {
        var costs = new[] { new FarmTrainingResourceCost(CityResourceBalances.BaseResourceType, 3, 500) };

        Assert.Equal(0u, FarmCatalog.MaximumAffordableTrainCount(
            costs, new CityResourceBalances(Food: 100, Wood: 0, Steel: 0, Oil: 0)));
    }

    [Fact]
    public void EstimatedTrainingBatch_UsesHeadquartersCapacityAndAvailableResources()
    {
        Assert.Equal(200u, FarmCatalog.EstimatedTrainBatchCount(1, null));
        Assert.Equal(500u, FarmCatalog.EstimatedTrainBatchCount(30, null));
        Assert.Equal(75u, FarmCatalog.EstimatedTrainBatchCount(20,
            new CityResourceBalances(Food: 25_000, Wood: 25_000, Steel: 25_000, Oil: 0)));
        Assert.Equal(1u, FarmCatalog.EstimatedTrainBatchCount(20,
            new CityResourceBalances(Food: 500, Wood: 0, Steel: 0, Oil: 0)));
        Assert.Equal(0u, FarmCatalog.EstimatedTrainBatchCount(20,
            new CityResourceBalances(Food: 0, Wood: 0, Steel: 0, Oil: 0)));
    }

    [Fact]
    public void FarmCatalog_EffectiveLoadReplacesStaleDefaultWithTroopRankCapacity()
    {
        Assert.Equal(16UL, FarmCatalog.EffectiveLoad(new FarmTroopDefinition
        {
            Id = 113, Type = 1, Rank = 3, Load = 100
        }));
        Assert.Equal(12UL, FarmCatalog.EffectiveLoad(new FarmTroopDefinition
        {
            Id = 141, Type = 1, Rank = 1, Load = 8
        }));
        Assert.Equal(20UL, FarmCatalog.EffectiveLoad(new FarmTroopDefinition
        {
            Id = 120, Type = 2, Rank = 5, Load = 20
        }));
        Assert.Equal(32UL, FarmCatalog.EffectiveLoad(new FarmTroopDefinition
        {
            Id = 301, Type = FarmCatalog.VehicleType, Rank = 1, Load = 32
        }));
    }

    [Fact]
    public void AutoComposition_SelectsAvailableHeroAndFitsTroopsWithinMarchCapacity()
    {
        var troop = FarmCatalog.Troops
            .Where(candidate => candidate.Type != FarmCatalog.VehicleType && candidate.Load > 0)
            .OrderByDescending(candidate => candidate.Rank)
            .First();
        var capacity = FarmCatalog.MarchCapacity(40);
        var heroes = new[]
        {
            new HeroRecord { Id = 10, Level = 1, BattlePower = 10 },
            new HeroRecord { Id = 11, Level = 1, BattlePower = 100 }
        };
        var troops = new[] { new TroopRecord { Id = troop.Id, Count = 100_000 } };

        var formation = AutoFarmCompositionPlanner.Select(
            heroes, troops, new HashSet<ulong>(), new Dictionary<uint, ulong>(),
            capacity, capacity);

        Assert.NotNull(formation);
        Assert.Equal(11UL, formation!.HeroId);
        Assert.Equal(10UL, formation.Hero2Id);
        Assert.Equal(troop.Id, formation.TroopId);
        Assert.True(formation.TroopCount <= capacity);
        Assert.True(formation.TroopCount * FarmCatalog.LoadOf(troop.Id) <= capacity + FarmCatalog.LoadOf(troop.Id));
    }

    [Fact]
    public void AutoComposition_UsesGatherersExclusivelyUntilNoneRemain()
    {
        var troop = FarmCatalog.Troops
            .First(candidate => candidate.Type != FarmCatalog.VehicleType && candidate.Load > 0);
        var heroes = new[]
        {
            new HeroRecord { Id = 9001, Level = 60, BattlePower = 100_000 },
            new HeroRecord { Id = 1018, Level = 20, BattlePower = 1_000 },
            new HeroRecord { Id = 9002, Level = 55, BattlePower = 80_000 }
        };
        var troops = new[] { new TroopRecord { Id = troop.Id, Count = 100_000 } };
        var capacity = FarmCatalog.MarchCapacity(40);

        var twoGatherers = AutoFarmCompositionPlanner.Select(
            heroes, troops, new HashSet<ulong>(), new Dictionary<uint, ulong>(), capacity, capacity);
        var reservedLeader = AutoFarmCompositionPlanner.Select(
            heroes, troops, new HashSet<ulong>(), new Dictionary<uint, ulong>(), capacity, capacity,
            reserveGatherersForOtherMarchLeaders: true);
        var combatFallback = AutoFarmCompositionPlanner.Select(
            heroes.Where(hero => hero.Id != 1018), troops, new HashSet<ulong>(),
            new Dictionary<uint, ulong>(), capacity, capacity);

        Assert.NotNull(twoGatherers);
        Assert.Equal(1018UL, twoGatherers!.HeroId);
        Assert.True(AutoFarmCompositionPlanner.IsGatherer(
            new HeroRecord { Id = 1018, Level = 1 }));
        Assert.True(AutoFarmCompositionPlanner.IsGatherer(
            new HeroRecord { Id = 1002, Level = 1 }));
        Assert.NotNull(reservedLeader);
        Assert.Equal(0UL, reservedLeader!.Hero2Id);
        Assert.NotNull(combatFallback);
        Assert.Equal(9001UL, combatFallback.HeroId);
    }

    [Fact]
    public void AutoComposition_UsesExplicitHeroPairInsteadOfAutomaticSelection()
    {
        var troop = FarmCatalog.Troops
            .First(candidate => candidate.Type != FarmCatalog.VehicleType && candidate.Load > 0);
        var formation = AutoFarmCompositionPlanner.Select(
            [
                new HeroRecord { Id = 9001, Level = 60 },
                new HeroRecord { Id = 1018, Level = 20 },
                new HeroRecord { Id = 9002, Level = 50 }
            ],
            [new TroopRecord { Id = troop.Id, Count = 100_000 }],
            new HashSet<ulong>(), new Dictionary<uint, ulong>(),
            FarmCatalog.MarchCapacity(40), FarmCatalog.MarchCapacity(40),
            preferredHero1: 9001, preferredHero2: 9002);

        Assert.NotNull(formation);
        Assert.Equal(9001UL, formation!.HeroId);
        Assert.Equal(9002UL, formation.Hero2Id);
    }

    [Fact]
    public void AutoComposition_AllowsAutomaticLeaderWithManuallySelectedAssistant()
    {
        var troop = FarmCatalog.Troops
            .First(candidate => candidate.Type != FarmCatalog.VehicleType && candidate.Load > 0);
        var formation = AutoFarmCompositionPlanner.Select(
            [
                new HeroRecord { Id = 9001, Level = 60 },
                new HeroRecord { Id = 1018, Level = 20 },
                new HeroRecord { Id = 9002, Level = 50 }
            ],
            [new TroopRecord { Id = troop.Id, Count = 100_000 }],
            new HashSet<ulong>(), new Dictionary<uint, ulong>(),
            FarmCatalog.MarchCapacity(40), FarmCatalog.MarchCapacity(40),
            preferredHero2: 9002);

        Assert.NotNull(formation);
        Assert.Equal(1018UL, formation!.HeroId);
        Assert.Equal(9002UL, formation.Hero2Id);
    }

    [Fact]
    public void AutoComposition_UsesFullTileStockAndCapsAtMarchTroopCapacity()
    {
        var capacity = FarmCatalog.MarchCapacity(40);
        var troop = FarmCatalog.Troops
            .First(candidate => candidate.Type is 1 or 2 or 3);
        var effectiveLoad = FarmCatalog.LoadOf(troop.Id);
        var troops = new[] { new TroopRecord { Id = troop.Id, Count = ulong.MaxValue } };
        var heroes = new[] { new HeroRecord { Id = 10, Level = 1 } };

        var fullTile = AutoFarmCompositionPlanner.Select(
            heroes, troops, new HashSet<ulong>(), new Dictionary<uint, ulong>(), capacity, 1_100_000);
        var overCapacityTile = AutoFarmCompositionPlanner.Select(
            heroes, troops, new HashSet<ulong>(), new Dictionary<uint, ulong>(), capacity, ulong.MaxValue);

        Assert.NotNull(fullTile);
        Assert.Equal(1_100_000 / effectiveLoad + (1_100_000 % effectiveLoad == 0 ? 0UL : 1UL),
            fullTile!.TroopCount);
        Assert.True(fullTile.TroopCount > 11_000);
        Assert.NotNull(overCapacityTile);
        Assert.Equal(capacity, overCapacityTile!.TroopCount);
    }

    [Fact]
    public void AutoComposition_CanFallBackToOneAvailableHero()
    {
        var troop = FarmCatalog.Troops
            .First(candidate => candidate.Type != FarmCatalog.VehicleType && candidate.Load > 0);
        var formation = AutoFarmCompositionPlanner.Select(
            [new HeroRecord { Id = 10, Level = 1 }, new HeroRecord { Id = 11, Level = 1 }],
            [new TroopRecord { Id = troop.Id, Count = 100_000 }],
            new HashSet<ulong>(), new Dictionary<uint, ulong>(),
            FarmCatalog.MarchCapacity(40), 1_000,
            maxHeroes: 1);

        Assert.NotNull(formation);
        Assert.NotEqual(0UL, formation!.HeroId);
        Assert.Equal(0UL, formation.Hero2Id);
    }

    [Fact]
    public void AutoComposition_DoesNotReuseReservedHeroOrTroops()
    {
        var troop = FarmCatalog.Troops
            .First(candidate => candidate.Type != FarmCatalog.VehicleType && candidate.Load > 0);
        var selected = AutoFarmCompositionPlanner.Select(
            [new HeroRecord { Id = 10, BattlePower = 10 }],
            [new TroopRecord { Id = troop.Id, Count = 100 }],
            new HashSet<ulong> { 10 },
            new Dictionary<uint, ulong> { [troop.Id] = 100 },
            FarmCatalog.MarchCapacity(40), 1_000);

        Assert.Null(selected);
    }

    [Fact]
    public void ClassifyStop_PrefersNearbyNodeOverNearbyCastle()
    {
        var stop = FarmMarchGeometry.ClassifyStop(
            x: 1050, y: 1050,
            hasCastle: true, castleX: 1000, castleY: 1000,
            hasNode: true, nodeX: 1060, nodeY: 1060);

        Assert.Equal(FarmMarchStop.AtNode, stop);
    }

    [Fact]
    public void ClassifyStop_ReturnsHomeWhenCloserToCastle()
    {
        var stop = FarmMarchGeometry.ClassifyStop(
            x: 3000, y: 3000,
            hasCastle: true, castleX: 3000, castleY: 3000,
            hasNode: true, nodeX: 50000, nodeY: 50000);

        Assert.Equal(FarmMarchStop.Home, stop);
    }

    [Fact]
    public void RearmsRecalledSlots_OnlyForFreshStart()
    {
        Assert.True(FarmRecallPolicy.RearmsRecalledSlots(
            planWasRunning: false, nextPlanEnabled: true));
        Assert.False(FarmRecallPolicy.RearmsRecalledSlots(
            planWasRunning: true, nextPlanEnabled: true));
        Assert.False(FarmRecallPolicy.RearmsRecalledSlots(
            planWasRunning: false, nextPlanEnabled: false));
    }

    [Fact]
    public void ObserveMissing_TransientGapIsNotConclusiveUntilCacheTtlPasses()
    {
        var now = DateTime.UtcNow;
        var durations = FarmTargetDurations.Default;
        var machine = new FarmTargetMachine(42, new AutoFarmSlotPayload { Index = 0 },
            new WorldEntity { EntityId = 42, Kind = 103 }, now);

        // First absence: a view gap, not a vanished node.
        Assert.Equal(FarmTargetVerdict.AwaitingArrival, machine.ObserveMissing(now, durations));
        Assert.Equal(FarmTargetVerdict.AwaitingArrival,
            machine.ObserveMissing(now.AddMinutes(5), durations));

        // Still missing after the node-cache TTL: conclusive.
        Assert.Equal(FarmTargetVerdict.LostNodeGone,
            machine.ObserveMissing(now.Add(durations.NodeCacheTtl).AddMinutes(1), durations));
    }

    // Live-verified 2026-12-08 (GUI session, account 135): the march's
    // stationed-in/arrival stop and the node's free cache entry raced — the
    // free sighting ~0.5 s after arrival concluded "returned" mid-gather and
    // the re-dispatch earned a 5017 hero-busy rejection. A free sighting may
    // only conclude the gather once the 0x298D sync has actually seen the
    // node occupied (SeenOccupied) and the arrival grace has passed.
    [Fact]
    public void ObserveNode_ActiveViaArrivalStop_FreeSyncSightingsDoNotConcludeReturned()
    {
        var sentAt = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var machine = new FarmTargetMachine(42, new AutoFarmSlotPayload { Index = 0 },
            new WorldEntity { EntityId = 42, Kind = 103 }, sentAt);
        machine.MarkActivated(sentAt.AddSeconds(42));
        Assert.False(machine.SeenOccupied);

        var free = new WorldEntity { EntityId = 42, Kind = 103, IsOccupied = false, RemainingResource = 1_000_000 };
        Assert.Equal(FarmTargetVerdict.StillActive,
            machine.ObserveNode(free, sentAt.AddSeconds(42.5), FarmTargetDurations.Default));
        Assert.Equal(FarmTargetVerdict.StillActive,
            machine.ObserveNode(free, sentAt.AddSeconds(90), FarmTargetDurations.Default));
    }

    [Fact]
    public void ObserveNode_SeenOccupied_FreeWithinGraceWaits_FreeAfterGraceReturns()
    {
        var sentAt = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var machine = new FarmTargetMachine(42, new AutoFarmSlotPayload { Index = 0 },
            new WorldEntity { EntityId = 42, Kind = 103 }, sentAt);

        var occupied = new WorldEntity { EntityId = 42, Kind = 103, IsOccupied = true, RemainingResource = 1_000_000 };
        Assert.Equal(FarmTargetVerdict.Activated,
            machine.ObserveNode(occupied, sentAt.AddSeconds(10), FarmTargetDurations.Default));
        Assert.True(machine.SeenOccupied);

        var free = new WorldEntity { EntityId = 42, Kind = 103, IsOccupied = false, RemainingResource = 999_000 };
        // 5 s after activation: inside the arrival grace, not conclusive.
        Assert.Equal(FarmTargetVerdict.StillActive,
            machine.ObserveNode(free, sentAt.AddSeconds(15), FarmTargetDurations.Default));
        // 25 s after activation: the march really left the node.
        Assert.Equal(FarmTargetVerdict.Returned,
            machine.ObserveNode(free, sentAt.AddSeconds(35), FarmTargetDurations.Default));
    }

    [Fact]
    public void RecentlyResolvedNode_TracksTheSlotsLastNodeInsideTheWindow()
    {
        var sentAt = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var ledger = new FarmTargetLedger();
        ledger.Begin(0, 42, new AutoFarmSlotPayload { Index = 0 },
            new WorldEntity { EntityId = 42, Kind = 103 }, sentAt);
        var resolvedAt = sentAt.AddSeconds(60);
        ledger.Resolve(0, returned: true, resolvedAt);

        Assert.True(ledger.RecentlyResolvedNode(0, 42, resolvedAt.AddMinutes(2), TimeSpan.FromMinutes(3)));
        Assert.False(ledger.RecentlyResolvedNode(0, 42, resolvedAt.AddMinutes(4), TimeSpan.FromMinutes(3)));
        Assert.False(ledger.RecentlyResolvedNode(0, 43, resolvedAt.AddMinutes(2), TimeSpan.FromMinutes(3)));
        Assert.False(ledger.RecentlyResolvedNode(1, 42, resolvedAt.AddMinutes(2), TimeSpan.FromMinutes(3)));
    }

    // An adopted march was never measured outbound, so its walk-home hold
    // used travel = 0 → the 15 s floor, while the real walk takes ~40 s:
    // the immediate re-dispatch earned a 5017. The caller-supplied distance
    // estimate must size the hold instead.
    [Fact]
    public void Resolve_WithTravelEstimate_HoldsByTheEstimateForUnmeasuredMarches()
    {
        var sentAt = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var ledger = new FarmTargetLedger();
        ledger.Begin(0, 42, new AutoFarmSlotPayload { Index = 0 },
            new WorldEntity { EntityId = 42, Kind = 103 }, sentAt);

        var resolvedAt = sentAt.AddSeconds(100);
        ledger.Resolve(0, returned: true, resolvedAt, travelEstimate: TimeSpan.FromSeconds(60));

        // 60 s trip → hold = 60*1.5 + 10 = 100 s (not the 15 s floor).
        Assert.Equal(resolvedAt.AddSeconds(100), ledger.RetryAtUtc(0));
    }

    [Fact]
    public void WorkerPolicy_KeepsWorkerOnlyWhileMarchesNeedWatching()
    {
        Assert.True(FarmWorkerPolicy.ShouldExit(
            stopRequested: true, planEnabled: true, liveTargets: 3));
        Assert.True(FarmWorkerPolicy.ShouldExit(
            stopRequested: false, planEnabled: false, liveTargets: 0));
        Assert.False(FarmWorkerPolicy.ShouldExit(
            stopRequested: false, planEnabled: false, liveTargets: 2));
    }

    private static FarmTargetMachine ActiveMachine(DateTime sentAt, TimeSpan travel)
    {
        var machine = new FarmTargetMachine(42, new AutoFarmSlotPayload { Index = 0 },
            new WorldEntity { EntityId = 42, Kind = 103 }, sentAt);
        machine.MarkActivated(sentAt + travel);
        return machine;
    }

    [Fact]
    public void EstimateGatherFinish_UsesLearnedDepletionRate()
    {
        var sentAt = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var machine = ActiveMachine(sentAt, TimeSpan.FromSeconds(20));
        machine.NoteRemainingResource(10_000, sentAt.AddSeconds(20));
        machine.NoteRemainingResource(9_000, sentAt.AddSeconds(70));

        // 1000 resources in 50 s = 20/s; 9000 left = 450 s from the last sample.
        var finish = machine.EstimateGatherFinishUtc(sentAt.AddSeconds(70), catalogRatePerSecond: null, marchLoad: 100_000);

        Assert.Equal(sentAt.AddSeconds(70 + 450), finish);
    }

    [Fact]
    public void EstimateGatherFinish_FallsBackToCatalogRateAndMarchLoad()
    {
        var sentAt = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var machine = ActiveMachine(sentAt, TimeSpan.FromSeconds(20));
        var sampleAt = sentAt.AddSeconds(20);
        machine.NoteRemainingResource(1_000_000, sampleAt);

        // March fills first: amount is the march load, not the whole stock.
        var finish = machine.EstimateGatherFinishUtc(sampleAt, catalogRatePerSecond: 35, marchLoad: 5_500);

        Assert.NotNull(finish);
        Assert.True(Math.Abs((finish!.Value - sampleAt).TotalSeconds - 5500.0 / 35) < 0.01);
    }

    [Fact]
    public void EstimateGatherFinish_IsNullBeforeEnteringTheFarm()
    {
        var sentAt = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var machine = new FarmTargetMachine(42, new AutoFarmSlotPayload { Index = 0 },
            new WorldEntity { EntityId = 42, Kind = 103 }, sentAt);

        Assert.Null(machine.EstimateGatherFinishUtc(sentAt.AddMinutes(1), 35, 5_500));
    }

    [Fact]
    public void EstimateHomeUtc_AddsReturnTripToGatherFinish()
    {
        var sentAt = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var machine = ActiveMachine(sentAt, TimeSpan.FromSeconds(20));
        machine.NoteRemainingResource(1_000, sentAt.AddSeconds(20));
        machine.NoteRemainingResource(500, sentAt.AddSeconds(45));
        // Learned rate: 500 in 25 s = 20/s; 500 left = 25 s of gathering.
        var at = sentAt.AddSeconds(45);
        var gatherFinish = machine.EstimateGatherFinishUtc(at, null, 100_000);
        Assert.Equal(at.AddSeconds(25), gatherFinish);

        var home = machine.EstimateHomeUtc(at, TimeSpan.FromSeconds(20), catalogRatePerSecond: null, marchLoad: 100_000);
        Assert.Equal(at.AddSeconds(45), home);
    }

    [Fact]
    public void EstimateHomeUtc_ReturningCountsFromGatherEnd()
    {
        var sentAt = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var machine = ActiveMachine(sentAt, TimeSpan.FromSeconds(20));
        var drainedAt = sentAt.AddSeconds(120);
        var verdict = machine.ObserveNode(
            new WorldEntity { EntityId = 42, Kind = 103, IsOccupied = true, RemainingResource = 0 },
            drainedAt, FarmTargetDurations.Default);

        Assert.Equal(FarmTargetVerdict.EnteredReturning, verdict);
        var home = machine.EstimateHomeUtc(drainedAt, TimeSpan.FromSeconds(60), catalogRatePerSecond: null, marchLoad: 100);
        Assert.Equal(drainedAt.AddSeconds(60), home);
        Assert.Null(machine.EstimateHomeUtc(drainedAt, outboundTravel: null, catalogRatePerSecond: null, marchLoad: 100));
    }
}
