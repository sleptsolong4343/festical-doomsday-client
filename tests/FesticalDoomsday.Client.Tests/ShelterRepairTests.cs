using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FesticalDoomsday.Client.Backend;

namespace FesticalDoomsday.Client.Tests;

/// <summary>Ruined shelter buildings and chessboard gift boxes.</summary>
public class ShelterRepairTests
{
    private const string Catalog = """
        {"schemaVersion":1,"rows":[
          {"noobId":10,"type":1004,"order":1,"frontGuideStep":0,"appear":[1,2],"lackGuide":0,
           "unlockRepair":[[2,1004]],"cost":[]},
          {"noobId":2,"type":1009,"order":0,"frontGuideStep":1001001,"appear":[1,1],"lackGuide":0,
           "unlockRepair":[],"cost":[[1,3,700],[1,4,700]]}
        ]}
        """;

    private static BrokenBuildingCatalog Load() =>
        BrokenBuildingCatalog.Load(() => new MemoryStream(Encoding.UTF8.GetBytes(Catalog)));

    private static readonly CityResourceBalances Rich = new(10_000, 10_000, 0, 0);

    [Fact]
    public void Find_MatchesChessboardRuinsByServerIndex()
    {
        var buildings = new[]
        {
            new CityBuildingInfo(11, 1004, 1, 3, 1),
            new CityBuildingInfo(12, 1004, 1, 3, 2),
            new CityBuildingInfo(13, 1004, 1, 3, 0)
        };

        var ruin = Assert.Single(Load().Find(10, buildings));

        Assert.Equal(12UL, ruin.Building.Id);
    }

    [Fact]
    public void Blocker_RequiresZoneGuideAndResources()
    {
        var catalog = Load();
        var chess = catalog.Find(10, new[] { new CityBuildingInfo(12, 1004, 1, 3, 2) }).Single().Rule;
        var classic = catalog.Find(2, new[] { new CityBuildingInfo(5, 1009, 0, 3, 0) }).Single().Rule;
        var none = new HashSet<uint>();
        var guide = new HashSet<uint> { 1001001 };

        Assert.NotNull(BrokenBuildingCatalog.Blocker(chess, 1, none, new HashSet<uint> { 1004 }, Rich));
        Assert.NotNull(BrokenBuildingCatalog.Blocker(chess, 2, none, none, Rich));
        Assert.Null(BrokenBuildingCatalog.Blocker(chess, 2, none, new HashSet<uint> { 1004 }, Rich));
        Assert.NotNull(BrokenBuildingCatalog.Blocker(classic, 1, none, none, Rich));
        Assert.NotNull(BrokenBuildingCatalog.Blocker(classic, 1, guide, none, new(699, 700, 0, 0)));
        Assert.Null(BrokenBuildingCatalog.Blocker(classic, 1, guide, none, new(700, 700, 0, 0)));
    }

    [Fact]
    public void EmbeddedCatalog_Loads()
    {
        var catalog = BrokenBuildingCatalog.Load(() => typeof(BrokenBuildingCatalog).Assembly
            .GetManifestResourceStream("FesticalDoomsday.Client.Assets.broken_buildings.json"));

        Assert.NotEmpty(catalog.Find(10, new[] { new CityBuildingInfo(1, 1004, 1, 3, 1) }));
    }

    [Fact]
    public void Requests_CarryTheIdInFieldOne()
    {
        foreach (var (opcode, frame) in new[]
                 {
                     ((ushort)0x3B1F, Protocol.BuildRebuildingRequest(42)),
                     ((ushort)0x2739, Protocol.BuildCityActivateBuildingRequest(42)),
                     ((ushort)0x3BBF, Protocol.BuildChessBoardClaimBoxRewardRequest(42))
                 })
        {
            var decoded = Assert.Single(new Protocol.FrameReader().Feed(frame));

            Assert.Equal(opcode, decoded.Opcode);
            Assert.Equal(42UL, Protocol.GetVarint(Protocol.Parse(decoded.Body), 1));
        }
    }

    [Fact]
    public void RebuildingMessages_AreDecoded()
    {
        var info = Protocol.FVarint(1, 42);
        var list = Protocol.ParseAllRebuildingReply(Protocol.Concat(
            Protocol.FBytes(1, info), Protocol.FBytes(1, Protocol.FVarint(1, 43))));

        Assert.Equal(new ulong[] { 42, 43 }, list.BuildingIds);
        Assert.Equal(0, list.ErrorCode);
        Assert.Equal(42UL, Protocol.ParseRebuildingInfoNotice(Protocol.FBytes(1, info)));
        Assert.Equal(new ShelterStepReply(42, 5246), Protocol.ParseRebuildingReply(Protocol.Concat(
            Protocol.FVarint(1, 42), Protocol.FVarint(99, 5246))));
    }

    [Fact]
    public void BoxMessages_AreDecoded()
    {
        var attr = Protocol.Concat(Protocol.FVarint(1, 2), Protocol.FVarint(2, 1004), Protocol.FVarint(3, 9));
        var entry = Protocol.Concat(Protocol.FVarint(1, 7), Protocol.FBytes(2, attr));
        var boxes = Protocol.ParseChessBoardBoxInfoNotice(Protocol.FBytes(1, Protocol.FBytes(1, entry)));
        var resource = Protocol.Concat(Protocol.FVarint(1, 1), Protocol.FVarint(2, 4), Protocol.FVarint(3, 500));
        var claim = Protocol.ParseChessBoardClaimBoxRewardReply(Protocol.Concat(
            Protocol.FVarint(2, 7), Protocol.FBytes(3, resource)));

        Assert.Equal(new ChessBoardBox(7, 2, 1004, 9), Assert.Single(boxes));
        Assert.Equal(7u, claim.BoxId);
        Assert.Equal(0, claim.ErrorCode);
        Assert.Equal(500UL, Assert.Single(claim.Resources).Value);
    }

    [Fact]
    public void CityInfo_KeepsLevelZeroRecordsApart()
    {
        var ruin = Protocol.Concat(Protocol.FVarint(1, 5), Protocol.FVarint(2, 1009), Protocol.FVarint(5, 3));
        var snapshot = Protocol.ParseCityInfoSnapshot(Protocol.FBytes(1, Protocol.FBytes(1, ruin)));

        Assert.Empty(snapshot.Buildings);
        Assert.Equal(5UL, Assert.Single(snapshot.UnbuiltBuildings).Id);
    }
}
