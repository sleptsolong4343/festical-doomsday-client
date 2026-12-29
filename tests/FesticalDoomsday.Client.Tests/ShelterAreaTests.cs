using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FesticalDoomsday.Client.Backend;

namespace FesticalDoomsday.Client.Tests;

/// <summary>Shelter fog opening, city tasks and open-tile placement.</summary>
public class ShelterAreaTests
{
    private const string Catalog = """
        {"schemaVersion":1,"noobIds":[1],
         "fogs":[{"id":1,"guideStep":1001,"autoUnlock":1,"lastFog":0},
                 {"id":1001,"guideStep":5000,"autoUnlock":0,"lastFog":0},
                 {"id":1002,"guideStep":6000,"autoUnlock":0,"lastFog":1001}],
         "costTasks":[{"taskId":7,"cost":[[1,3,100]]}],
         "cells":[[0,0,0,1],[1,0,0,1001],[2,0,0,1002],[3,0,15,999]]}
        """;

    private static ShelterAreaCatalog Load() =>
        ShelterAreaCatalog.Load(() => new MemoryStream(Encoding.UTF8.GetBytes(Catalog)));

    [Fact]
    public void IsCellOpen_RequiresCastleLevelAndRecordedFog()
    {
        var areas = Load();
        var none = new HashSet<uint>();

        Assert.True(areas.IsCellOpen(0, 0, 1, 1, none));
        Assert.False(areas.IsCellOpen(1, 0, 1, 30, none));
        Assert.True(areas.IsCellOpen(1, 0, 1, 1, new HashSet<uint> { 5000 }));
        Assert.False(areas.IsCellOpen(3, 0, 1, 14, none));
        Assert.True(areas.IsCellOpen(3, 0, 1, 15, none));
        Assert.False(areas.IsCellOpen(9, 9, 1, 30, none));
        // An unknown tutorial variant is only gated by the castle level.
        Assert.True(areas.IsCellOpen(1, 0, 42, 1, none));
    }

    [Fact]
    public void NextFogToOpen_FollowsThePredecessorChain()
    {
        var areas = Load();
        var recorded = new HashSet<uint>();

        Assert.Equal(1001u, areas.NextFogToOpen(1, recorded, _ => false)!.Id);
        Assert.Null(areas.NextFogToOpen(1, recorded, guide => guide == 5000));
        recorded.Add(5000);
        Assert.Equal(1002u, areas.NextFogToOpen(1, recorded, _ => false)!.Id);
        recorded.Add(6000);
        Assert.Null(areas.NextFogToOpen(1, recorded, _ => false));
        Assert.Equal(100UL, Assert.Single(areas.CostOf(7)!).Amount);
        Assert.Null(areas.CostOf(8));
    }

    [Fact]
    public void EmbeddedCatalog_Loads()
    {
        var areas = ShelterAreaCatalog.Load(() => typeof(ShelterAreaCatalog).Assembly
            .GetManifestResourceStream("FesticalDoomsday.Client.Assets.shelter_areas.json"));

        Assert.NotNull(areas.NextFogToOpen(1, new HashSet<uint>(), _ => false));
    }

    [Fact]
    public void FindFreeCoord_RequiresTheWholeFootprintToBeOpen()
    {
        var buildings = new[] { new CityBuildingInfo(1, 1000, 5, 0, 0, 10, 10, true) };

        var coord = CityPlacement.FindFreeCoord(
            buildings, 1002, 2, _ => 2, new HashSet<(uint, int, int)>(),
            (x, y) => x >= 20 && y >= 10);

        Assert.NotNull(coord);
        Assert.True(coord.Value.X >= 20 && coord.Value.Y >= 10);
    }

    [Theory]
    [InlineData(Protocol.TaskCityCostRequest)]
    [InlineData(Protocol.TaskCityTaskAwardRequest)]
    [InlineData(Protocol.NoviceRecordStep)]
    public void ShelterRequests_CarryTheIdInFieldOne(ushort opcode)
    {
        var frame = opcode switch
        {
            Protocol.TaskCityCostRequest => Protocol.BuildTaskCityCostRequest(2081901),
            Protocol.TaskCityTaskAwardRequest => Protocol.BuildTaskCityTaskAwardRequest(2081901),
            _ => Protocol.BuildNoviceRecordStep(2081901)
        };

        var decoded = Assert.Single(new Protocol.FrameReader().Feed(frame));

        Assert.Equal(opcode, decoded.Opcode);
        Assert.Equal(2081901UL, Protocol.GetVarint(Protocol.Parse(decoded.Body), 1));
    }

    [Fact]
    public void ShelterReplies_AreDecoded()
    {
        var cost = Protocol.ParseTaskCityCostReply(Protocol.Concat(
            Protocol.FVarint(1, 12), Protocol.FVarint(2, 7)));
        var claim = Protocol.ParseTaskCityTaskAwardReply(Protocol.Concat(
            Protocol.FVarint(1, 7), Protocol.FVarint(99, 3)));
        var records = Protocol.ParsePlayerAllNoviceRecordNotice(Protocol.Concat(
            Protocol.FVarint(1, 1001), Protocol.FBytes(1, [0x01, 0x02])));
        var task = Protocol.Concat(Protocol.FVarint(1, 7), Protocol.FVarint(2, 2));
        var tasks = Protocol.ParseTaskInfoCityTasks(Protocol.FBytes(4, Protocol.FBytes(2, task)));

        Assert.Equal(new ShelterStepReply(7, 12), cost);
        Assert.Equal(new ShelterStepReply(7, 3), claim);
        Assert.Equal(new uint[] { 1001, 1, 2 }, records);
        Assert.Equal(new ActivityTaskEntry(7, 2, 0), Assert.Single(tasks));
        Assert.Equal(7u, Protocol.ParseTaskCityTaskUpdateNotice(Protocol.FBytes(1, task))!.TaskId);
    }

    [Fact]
    public void CityInfo_CarriesTheNoobId()
    {
        var snapshot = Protocol.ParseCityInfoSnapshot(Protocol.FBytes(1, Protocol.FVarint(7, 4)));

        Assert.Equal(4u, snapshot.NoobId);
    }
}
