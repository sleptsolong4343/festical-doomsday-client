using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FesticalDoomsday.Client.Backend;

namespace FesticalDoomsday.Client.Tests;

/// <summary>Chessboard fog zones and ruin clearing.</summary>
public class ChessboardTests
{
    private const string Catalog = """
        {"schemaVersion":1,
         "boards":[{"noobId":10,
           "cells":[[100],[101,1],[102,2,3],[103,4]],
           "zones":[[1001,1],[1002,3]]}],
         "functions":[[1,1],[2,5,1001],[3,1],[4,1]],
         "cleanTasks":[77]}
        """;

    private static ChessboardCatalog Load() =>
        ChessboardCatalog.Load(() => new MemoryStream(Encoding.UTF8.GetBytes(Catalog)));

    [Fact]
    public void CurrentStep_WalksCellsInOrder()
    {
        var board = Load();

        Assert.Equal(new ChessStep(101, 1, 1, 0), board.CurrentStep(10, 100, new HashSet<uint>()));
        Assert.Equal(new ChessStep(102, 2, 5, 1), board.CurrentStep(10, 101, new HashSet<uint> { 1 }));
        Assert.Equal(new ChessStep(102, 3, 1, 2), board.CurrentStep(10, 102, new HashSet<uint> { 2 }));
        Assert.Null(board.CurrentStep(10, 103, new HashSet<uint> { 4 }));
        Assert.Null(board.CurrentStep(10, 999, new HashSet<uint>()));
        Assert.Null(board.CurrentStep(1, 100, new HashSet<uint>()));
        Assert.False(ChessboardCatalog.CanFinishDirectly(5));
        Assert.True(board.IsCleanTask(77));
    }

    [Fact]
    public void NextZone_OpensOnlyAfterItsConditionFunction()
    {
        var board = Load();
        var none = new HashSet<uint>();

        Assert.Equal(new ChessZone(1001, 1, false), board.NextZone(10, 101, none, none));
        Assert.Equal(new ChessZone(1001, 1, true), board.NextZone(10, 102, none, none));
        var cleared = new HashSet<uint> { 1001 };
        Assert.Equal(new ChessZone(1002, 3, false), board.NextZone(10, 102, new HashSet<uint> { 2 }, cleared));
        Assert.Equal(new ChessZone(1002, 3, true), board.NextZone(10, 102, new HashSet<uint> { 2, 3 }, cleared));
        cleared.Add(1002);
        Assert.Null(board.NextZone(10, 103, none, cleared));
    }

    [Fact]
    public void EmbeddedCatalog_CoversTheChessboardVariants()
    {
        var board = ChessboardCatalog.Load(() => typeof(ChessboardCatalog).Assembly
            .GetManifestResourceStream("FesticalDoomsday.Client.Assets.chessboard.json"));

        Assert.All(new uint[] { 6, 8, 9, 10, 11 }, noobId => Assert.True(board.HasBoard(noobId)));
        var first = board.CurrentStep(10, 10000, new HashSet<uint>());
        Assert.Equal((10001u, 10001u), (first!.CellId, first.FunctionId));
        Assert.Equal(1004u, board.KsStageOf(10009));
    }

    [Fact]
    public void KsStageOf_OnlyKsBattlesHaveAStage()
    {
        var board = Load();

        Assert.Equal(1001u, board.KsStageOf(2));
        Assert.Equal(0u, board.KsStageOf(1));
        Assert.Equal(0u, board.KsStageOf(99));
    }

    [Fact]
    public void KsFormations_TrySavedThenStrongestHeroes()
    {
        HeroRecord[] heroes =
        [
            new() { Id = 11, BattlePower = 10 },
            new() { Id = 12, BattlePower = 40 },
            new() { Id = 13, BattlePower = 30 },
            new() { Id = 14, BattlePower = 20 }
        ];

        var formations = ChessboardCatalog.KsFormations(
            heroes, new Dictionary<uint, uint> { [2] = 11, [3] = 999 });

        Assert.Equal(3, formations.Count);
        Assert.Equal(new Dictionary<uint, uint> { [2] = 11 }, formations[0]);
        Assert.Equal(new Dictionary<uint, uint> { [1] = 12, [2] = 13, [3] = 14 }, formations[1]);
        Assert.Equal(new Dictionary<uint, uint> { [1] = 12 }, formations[2]);
        Assert.Empty(ChessboardCatalog.KsFormations([], new Dictionary<uint, uint>()));
    }

    [Fact]
    public void KsBattlePackets_RoundTrip()
    {
        var query = Decode(Protocol.BuildNewbieKsBattleStageInfoRequest());
        var fight = Decode(Protocol.BuildNewbieKsBattleFightStageRequest(
            1004, new Dictionary<uint, uint> { [1] = 12 }));

        Assert.Equal(Protocol.NewbieKsBattleStageInfoRequest, query.Opcode);
        Assert.Empty(query.Body);
        Assert.Equal(Protocol.NewbieKsBattleFightStageRequest, fight.Opcode);
        Assert.Equal(1004UL, Field(fight.Body, 1));
        var expectedFormation = Protocol.FBytes(1, Protocol.Concat(Protocol.FVarint(1, 1), Protocol.FVarint(2, 12)));
        Assert.Equal(Protocol.Concat(Protocol.FVarint(1, 1004), Protocol.FBytes(2, expectedFormation)), fight.Body);

        Assert.Equal(new ShelterStepReply(1004, 0), Protocol.ParseNewbieKsBattleFightStageReply(
            Protocol.FVarint(2, 1004)));
        Assert.Equal(5, Protocol.ParseNewbieKsBattleFightStageReply(Protocol.FVarint(1, 5)).ErrorCode);

        var info = Protocol.ParseNewbieKsBattleStageInfoReply(Protocol.Concat(
            Protocol.FBytes(2, expectedFormation),
            Protocol.FVarint(5, 1001),
            Protocol.FVarint(5, 1003)));
        Assert.Equal(0, info.ErrorCode);
        Assert.Equal(new uint[] { 1001, 1003 }, info.ClearedStages);
        Assert.Equal(new Dictionary<uint, uint> { [1] = 12 }, info.LastFormation);
    }

    [Fact]
    public void Requests_CarryTheirFields()
    {
        var zone = Decode(Protocol.BuildChessBoardClearZoneRequest(1001));
        var finish = Decode(Protocol.BuildChessBoardFinishFuncRequest(10002, 7));
        var ruin = Decode(Protocol.BuildTaskClientActionCompleteRequest(2081901));

        Assert.Equal((Protocol.ChessBoardClearZoneRequest, 1001UL), (zone.Opcode, Field(zone.Body, 1)));
        Assert.Equal(Protocol.ChessBoardFinishFuncRequest, finish.Opcode);
        Assert.Equal((10002UL, 7UL), (Field(finish.Body, 1), Field(finish.Body, 2)));
        Assert.Equal(Protocol.TaskClientActionCompleteRequest, ruin.Opcode);
        Assert.Equal((8UL, 2081901UL, 1UL), (Field(ruin.Body, 1), Field(ruin.Body, 2), Field(ruin.Body, 3)));
    }

    [Fact]
    public void NoticesAndReplies_AreDecoded()
    {
        var cell = Protocol.ParseChessBoardCurCellNotice(Protocol.Concat(
            Protocol.FVarint(1, 102), Protocol.FBytes(2, [0x02, 0x03])));
        var zones = Protocol.ParseChessBoardZoneInfoNotice(Protocol.FBytes(1, [0x01, 0x02]));

        Assert.Equal(102u, cell.CellId);
        Assert.Equal(new uint[] { 2, 3 }, cell.CompletedFunctionIds);
        Assert.Equal(new uint[] { 1, 2 }, zones);
        Assert.Equal(new ShelterStepReply(9, 4), Protocol.ParseChessBoardClearZoneReply(
            Protocol.Concat(Protocol.FVarint(1, 4), Protocol.FVarint(2, 9))));
        Assert.Equal(new ShelterStepReply(7, 0), Protocol.ParseChessBoardFinishFuncReply(
            Protocol.Concat(Protocol.FVarint(2, 102), Protocol.FVarint(3, 7))));
    }

    private static (ushort Opcode, byte[] Body) Decode(byte[] frame)
    {
        var decoded = Assert.Single(new Protocol.FrameReader().Feed(frame));
        return (decoded.Opcode, decoded.Body);
    }

    private static ulong Field(byte[] body, int number) => Protocol.GetVarint(Protocol.Parse(body), number);
}
