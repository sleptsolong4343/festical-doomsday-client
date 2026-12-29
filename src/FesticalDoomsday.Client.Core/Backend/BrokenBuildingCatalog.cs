using System.Text.Json;

namespace FesticalDoomsday.Client.Backend;

/// <summary>One row of the client's <c>city_building_broken</c> table.</summary>
public sealed record BrokenBuildingRule(
    uint NoobId, uint BuildingType, uint Order, uint FrontGuideStep,
    uint AppearType, uint AppearValue, uint LackGuide,
    IReadOnlyList<(uint Type, uint Value)> UnlockRepair,
    IReadOnlyList<(uint Kind, uint Id, ulong Amount)> Cost);

/// <summary>A city building the game client draws as a ruin until it is rebuilt.</summary>
public sealed record BrokenBuilding(CityBuildingInfo Building, BrokenBuildingRule Rule);

/// <summary>
/// The ruined shelter buildings with the wrench icon (<c>broken_buildings.json</c>,
/// cut from the game config by Update Client). The server's city list carries
/// them as ordinary buildings; the client decides from this table and the
/// rebuilt list which of them are still broken and may be repaired.
/// </summary>
public sealed class BrokenBuildingCatalog
{
    private const uint ConditionCastleLevel = 1;
    private const uint ConditionClearedZone = 2;
    private const uint ConditionGuideStep = 3;
    private const uint CostResource = 1;

    private readonly Dictionary<(uint NoobId, uint Type, uint Order), BrokenBuildingRule> _rules;

    private BrokenBuildingCatalog(Dictionary<(uint, uint, uint), BrokenBuildingRule> rules) => _rules = rules;

    /// <summary>The catalog refreshed by Update Client from the installed game client.</summary>
    public static string RuntimePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DlsResourceFarm",
        "broken_buildings.json");

    public static string DefaultPath =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "broken_buildings.json");

    public static BrokenBuildingCatalog LoadDefault()
    {
        var path = File.Exists(RuntimePath) ? RuntimePath : File.Exists(DefaultPath) ? DefaultPath : null;
        return path is null
            ? Load(() => typeof(BrokenBuildingCatalog).Assembly
                .GetManifestResourceStream("FesticalDoomsday.Client.Assets.broken_buildings.json"))
            : Load(() => File.OpenRead(path));
    }

    internal static BrokenBuildingCatalog Load(Func<Stream?> open)
    {
        using var stream = open()
            ?? throw new InvalidDataException("Broken building data is missing from the application package.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var version) || version != 1 ||
            !root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The broken building catalog has an unsupported shape.");
        }

        try
        {
            var rules = new Dictionary<(uint, uint, uint), BrokenBuildingRule>();
            foreach (var row in rows.EnumerateArray())
            {
                uint Number(string name) => row.GetProperty(name).GetUInt32();
                var appear = row.GetProperty("appear").EnumerateArray().Select(value => value.GetUInt32()).ToArray();
                var rule = new BrokenBuildingRule(
                    Number("noobId"), Number("type"), Number("order"), Number("frontGuideStep"),
                    appear.Length == 2 ? appear[0] : 0, appear.Length == 2 ? appear[1] : 0,
                    Number("lackGuide"),
                    row.GetProperty("unlockRepair").EnumerateArray()
                        .Select(entry => (entry[0].GetUInt32(), entry[1].GetUInt32()))
                        .ToList(),
                    row.GetProperty("cost").EnumerateArray()
                        .Select(entry => (entry[0].GetUInt32(), entry[1].GetUInt32(), entry[2].GetUInt64()))
                        .ToList());
                rules[(rule.NoobId, rule.BuildingType, rule.Order)] = rule;
            }

            if (rules.Count == 0)
                throw new InvalidDataException("The broken building catalog is empty.");
            return new BrokenBuildingCatalog(rules);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException
                                              or FormatException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("The broken building catalog is malformed.", exception);
        }
    }

    /// <summary>The NoobIds that use the chessboard shelter (the client's "90 grid").</summary>
    public static bool IsChessBoardVariant(uint noobId) => noobId > 8 && noobId != 11;

    /// <summary>
    /// Every listed building the table knows as a ruin, including already
    /// rebuilt ones. A row is matched by type and order: the server's Index on
    /// chessboard variants, the position among buildings of that type otherwise.
    /// </summary>
    public IReadOnlyList<BrokenBuilding> Find(uint noobId, IEnumerable<CityBuildingInfo> buildings)
    {
        var found = new List<BrokenBuilding>();
        foreach (var sameType in buildings.GroupBy(building => building.Type).OrderBy(group => group.Key))
        {
            var position = 0u;
            foreach (var building in sameType.OrderBy(building => building.Index).ThenBy(building => building.Id))
            {
                var order = !IsChessBoardVariant(noobId) ? position++
                    : building.Index > 0 ? building.Index - 1
                    : uint.MaxValue;
                if (_rules.TryGetValue((noobId, building.Type, order), out var rule))
                    found.Add(new BrokenBuilding(building, rule));
            }
        }

        return found;
    }

    /// <summary>Why the client would not repair this ruin yet; null when it can be repaired now.</summary>
    public static string? Blocker(
        BrokenBuildingRule rule, uint castleLevel, IReadOnlySet<uint> guideSteps,
        IReadOnlySet<uint> clearedZones, CityResourceBalances balances)
    {
        if (IsChessBoardVariant(rule.NoobId))
        {
            if (rule.AppearType == 1 && castleLevel < rule.AppearValue)
                return $"castle level {rule.AppearValue}";
            if (rule.AppearType == 2 && !guideSteps.Contains(rule.AppearValue))
                return $"guide step {rule.AppearValue}";
            foreach (var (type, value) in rule.UnlockRepair)
            {
                var (met, need) = type switch
                {
                    ConditionCastleLevel => (castleLevel >= value, $"castle level {value}"),
                    ConditionClearedZone => (clearedZones.Contains(value), $"fog zone {value}"),
                    ConditionGuideStep => (guideSteps.Contains(value), $"guide step {value}"),
                    _ => (true, string.Empty)
                };
                if (!met)
                    return need;
            }
        }
        else if (rule.FrontGuideStep != 0 && !guideSteps.Contains(rule.FrontGuideStep))
        {
            return $"guide step {rule.FrontGuideStep}";
        }

        if (rule.LackGuide != 0 && !guideSteps.Contains(rule.LackGuide))
            return $"guide step {rule.LackGuide}";

        foreach (var (kind, id, amount) in rule.Cost)
        {
            if (kind != CostResource)
                return $"{amount} of item {id}";
            var available = balances.Get(CityResourceBalances.BaseResourceType, id);
            if (available < amount)
                return $"{amount} of resource {id} (have {available})";
        }

        return null;
    }
}
