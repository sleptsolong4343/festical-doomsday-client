using System.Text.Json;

namespace FesticalDoomsday.Client.Backend;

/// <summary>The function a chessboard walk is waiting on.</summary>
public sealed record ChessStep(uint CellId, uint FunctionId, int Type, int PathIndex);

/// <summary>The first fog zone that was not cleared yet and the function it waits for.</summary>
public sealed record ChessZone(uint ZoneId, uint ConditionFunctionId, bool ConditionMet);

/// <summary>
/// The newbie chessboard of some tutorial variants (<c>chessboard.json</c>, cut
/// from the game config by Update Client). Its cells are walked in order by
/// finishing their functions; each finished condition function lets one shelter
/// fog zone be cleared.
/// </summary>
public sealed class ChessboardCatalog
{
    private const int RewardType = 1;
    private const int FeatureUnlockType = 2;
    private const int KsBattleType = 5;

    private readonly Dictionary<uint, Board> _boards;
    private readonly Dictionary<uint, int> _functionTypes;
    private readonly Dictionary<uint, uint> _ksStages;
    private readonly HashSet<uint> _cleanTasks;

    private sealed record Board(
        List<(uint CellId, uint FunctionId)> Path,
        Dictionary<uint, int> CellStarts,
        List<(uint ZoneId, uint ConditionFunctionId)> Zones);

    private ChessboardCatalog(
        Dictionary<uint, Board> boards, Dictionary<uint, int> functionTypes,
        Dictionary<uint, uint> ksStages, HashSet<uint> cleanTasks)
    {
        _boards = boards;
        _functionTypes = functionTypes;
        _ksStages = ksStages;
        _cleanTasks = cleanTasks;
    }

    /// <summary>The catalog refreshed by Update Client from the installed game client.</summary>
    public static string RuntimePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DlsResourceFarm",
        "chessboard.json");

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "Assets", "chessboard.json");

    public static ChessboardCatalog LoadDefault()
    {
        static ChessboardCatalog Embedded() => Load(() => typeof(ChessboardCatalog).Assembly
            .GetManifestResourceStream("FesticalDoomsday.Client.Assets.chessboard.json"));

        var path = File.Exists(RuntimePath) ? RuntimePath : File.Exists(DefaultPath) ? DefaultPath : null;
        if (path is null)
            return Embedded();

        var catalog = Load(() => File.OpenRead(path));
        // A catalog refreshed by an older version carries no KS battle stage ids.
        if (catalog._ksStages.Count == 0)
        {
            foreach (var (functionId, stageId) in Embedded()._ksStages)
            {
                if (catalog._functionTypes.GetValueOrDefault(functionId) == KsBattleType)
                    catalog._ksStages[functionId] = stageId;
            }
        }

        return catalog;
    }

    internal static ChessboardCatalog Load(Func<Stream?> open)
    {
        using var stream = open()
            ?? throw new InvalidDataException("Chessboard data is missing from the application package.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var version) || version != 1 ||
            !root.TryGetProperty("boards", out var boardsValue) || boardsValue.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("functions", out var functions) || functions.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("cleanTasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The chessboard catalog has an unsupported shape.");
        }

        try
        {
            var boards = new Dictionary<uint, Board>();
            foreach (var board in boardsValue.EnumerateArray())
            {
                var path = new List<(uint CellId, uint FunctionId)>();
                var cellStarts = new Dictionary<uint, int>();
                foreach (var cell in board.GetProperty("cells").EnumerateArray())
                {
                    var values = cell.EnumerateArray().Select(value => value.GetUInt32()).ToArray();
                    cellStarts[values[0]] = path.Count;
                    path.AddRange(values.Skip(1).Select(functionId => (values[0], functionId)));
                }

                var zones = board.GetProperty("zones").EnumerateArray()
                    .Select(zone => (zone[0].GetUInt32(), zone[1].GetUInt32()))
                    .ToList();
                boards[board.GetProperty("noobId").GetUInt32()] = new Board(path, cellStarts, zones);
            }

            if (boards.Count == 0)
                throw new InvalidDataException("The chessboard catalog is empty.");

            return new ChessboardCatalog(
                boards,
                functions.EnumerateArray().ToDictionary(entry => entry[0].GetUInt32(), entry => entry[1].GetInt32()),
                functions.EnumerateArray().Where(entry => entry.GetArrayLength() > 2)
                    .ToDictionary(entry => entry[0].GetUInt32(), entry => entry[2].GetUInt32()),
                tasks.EnumerateArray().Select(value => value.GetUInt32()).ToHashSet());
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException
                                              or KeyNotFoundException or ArgumentException
                                              or IndexOutOfRangeException)
        {
            throw new InvalidDataException("The chessboard catalog has an unsupported shape.", exception);
        }
    }

    public bool HasBoard(uint noobId) => _boards.ContainsKey(noobId);

    /// <summary>Whether the client finishes this function without a battle or another player.</summary>
    public static bool CanFinishDirectly(int type) => type is RewardType or FeatureUnlockType;

    /// <summary>The KS battle stage a function has to win first, or 0 when it is not a KS battle.</summary>
    public uint KsStageOf(uint functionId) =>
        _functionTypes.GetValueOrDefault(functionId) == KsBattleType
            ? _ksStages.GetValueOrDefault(functionId)
            : 0;

    public static string FunctionTypeName(int type) => type switch
    {
        0 => "multiplier gate battle",
        RewardType => "reward",
        FeatureUnlockType => "feature unlock",
        3 => "social help",
        4 => "social gift chest",
        KsBattleType => "KS battle",
        7 => "science",
        8 => "K11 battle",
        _ => "unknown"
    };

    /// <summary>
    /// KS battle formations (position to hero id) to report a victory with, in
    /// the order they are tried: the one saved on the server, the three strongest
    /// owned heroes, then the strongest alone.
    /// </summary>
    public static List<Dictionary<uint, uint>> KsFormations(
        IReadOnlyList<HeroRecord> heroes, IReadOnlyDictionary<uint, uint> saved)
    {
        var owned = heroes
            .Where(hero => hero.Id is > 0 and <= uint.MaxValue)
            .OrderByDescending(hero => hero.BattlePower)
            .ThenByDescending(hero => hero.Level)
            .ThenByDescending(hero => hero.Star)
            .ThenBy(hero => hero.Id)
            .Select(hero => (uint)hero.Id)
            .ToList();
        var formations = new List<Dictionary<uint, uint>>();
        void Add(Dictionary<uint, uint> formation)
        {
            if (formation.Count > 0 && !formations.Any(other =>
                    other.Count == formation.Count && !other.Except(formation).Any()))
                formations.Add(formation);
        }

        Add(saved.Where(pair => owned.Contains(pair.Value)).ToDictionary(pair => pair.Key, pair => pair.Value));
        foreach (var size in new[] { 3, 1 })
        {
            Add(owned.Take(size).Select((heroId, index) => (Position: (uint)index + 1, HeroId: heroId))
                .ToDictionary(slot => slot.Position, slot => slot.HeroId));
        }

        return formations;
    }

    /// <summary>
    /// The first unfinished function at or after the account's current cell, or
    /// null when the board is finished or the cell is not part of it.
    /// </summary>
    public ChessStep? CurrentStep(uint noobId, uint cellId, IReadOnlySet<uint> completed)
    {
        if (!_boards.TryGetValue(noobId, out var board) || !board.CellStarts.TryGetValue(cellId, out var start))
            return null;

        for (var index = start; index < board.Path.Count; index++)
        {
            var (cell, functionId) = board.Path[index];
            if (!completed.Contains(functionId))
                return new ChessStep(cell, functionId, _functionTypes.GetValueOrDefault(functionId, -1), index);
        }

        return null;
    }

    /// <summary>
    /// The first zone not yet cleared, or null when every zone is cleared or the
    /// NoobId has no board. Zones are only ever cleared in this order.
    /// </summary>
    public ChessZone? NextZone(
        uint noobId, uint cellId, IReadOnlySet<uint> completed, IReadOnlySet<uint> cleared)
    {
        if (!_boards.TryGetValue(noobId, out var board))
            return null;

        foreach (var (zoneId, condition) in board.Zones)
        {
            if (cleared.Contains(zoneId))
                continue;

            var met = completed.Contains(condition);
            if (!met && board.CellStarts.ContainsKey(cellId))
            {
                var position = board.Path.FindIndex(entry => entry.FunctionId == condition);
                var current = CurrentStep(noobId, cellId, completed)?.PathIndex ?? board.Path.Count;
                met = position >= 0 && position < current;
            }

            return new ChessZone(zoneId, condition, met);
        }

        return null;
    }

    /// <summary>A city task that clears ruins and costs nothing.</summary>
    public bool IsCleanTask(uint taskId) => _cleanTasks.Contains(taskId);
}
