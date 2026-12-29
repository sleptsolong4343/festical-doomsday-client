using System.Text.Json;

namespace FesticalDoomsday.Client.Backend;

/// <summary>One fog-covered shelter area from <c>gameconfig_guide_fog</c>.</summary>
public sealed record ShelterFog(uint Id, uint GuideStep, uint AutoUnlock, uint LastFog);

/// <summary>
/// Shelter grid rules cut from the game config by Update Client
/// (<c>shelter_areas.json</c>). A tile is open once the castle reached its
/// unlock level and its fog (which depends on the account's NoobId) is either
/// absent, open by default, or already recorded as a finished guide step.
/// </summary>
public sealed class ShelterAreaCatalog
{
    private const uint NoFogGate = 999;

    private readonly uint[] _noobIds;
    private readonly Dictionary<(int X, int Y), (uint Unlock, uint[] Fogs)> _cells;
    private readonly Dictionary<uint, ShelterFog> _fogs;
    private readonly Dictionary<uint, IReadOnlyList<CityResourceRequirement>> _taskCosts;

    private ShelterAreaCatalog(
        uint[] noobIds,
        Dictionary<(int X, int Y), (uint Unlock, uint[] Fogs)> cells,
        Dictionary<uint, ShelterFog> fogs,
        Dictionary<uint, IReadOnlyList<CityResourceRequirement>> taskCosts)
    {
        _noobIds = noobIds;
        _cells = cells;
        _fogs = fogs;
        _taskCosts = taskCosts;
    }

    /// <summary>The catalog refreshed by Update Client from the installed game client.</summary>
    public static string RuntimePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DlsResourceFarm",
        "shelter_areas.json");

    public static string DefaultPath => Path.Combine(
        AppContext.BaseDirectory, "Assets", "shelter_areas.json");

    public static ShelterAreaCatalog LoadDefault()
    {
        if (File.Exists(RuntimePath))
            return Load(() => File.OpenRead(RuntimePath));
        if (File.Exists(DefaultPath))
            return Load(() => File.OpenRead(DefaultPath));
        return Load(() => typeof(ShelterAreaCatalog).Assembly.GetManifestResourceStream(
            "FesticalDoomsday.Client.Assets.shelter_areas.json"));
    }

    internal static ShelterAreaCatalog Load(Func<Stream?> open)
    {
        using var stream = open()
            ?? throw new InvalidDataException("Shelter area data is missing from the application package.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var version) || version != 1 ||
            !root.TryGetProperty("noobIds", out var noobs) || noobs.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("fogs", out var fogsValue) || fogsValue.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("costTasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("cells", out var cellsValue) || cellsValue.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The shelter area catalog has an unsupported shape.");
        }

        try
        {
            var noobIds = noobs.EnumerateArray().Select(value => value.GetUInt32()).ToArray();
            var fogs = fogsValue.EnumerateArray()
                .Select(fog => new ShelterFog(
                    fog.GetProperty("id").GetUInt32(),
                    fog.GetProperty("guideStep").GetUInt32(),
                    fog.GetProperty("autoUnlock").GetUInt32(),
                    fog.GetProperty("lastFog").GetUInt32()))
                .ToDictionary(fog => fog.Id);
            var taskCosts = tasks.EnumerateArray().ToDictionary(
                task => task.GetProperty("taskId").GetUInt32(),
                task => (IReadOnlyList<CityResourceRequirement>)task.GetProperty("cost").EnumerateArray()
                    .Select(cost => new CityResourceRequirement(
                        cost[0].GetUInt32(), cost[1].GetUInt32(), cost[2].GetUInt64()))
                    .ToArray());
            var cells = new Dictionary<(int X, int Y), (uint Unlock, uint[] Fogs)>();
            foreach (var cell in cellsValue.EnumerateArray())
            {
                var values = cell.EnumerateArray().Select(value => value.GetInt32()).ToArray();
                if (values.Length != 3 + noobIds.Length)
                    throw new InvalidDataException("A shelter tile has an unexpected shape.");
                cells[(values[0], values[1])] =
                    ((uint)values[2], values.Skip(3).Select(value => (uint)value).ToArray());
            }

            if (cells.Count == 0)
                throw new InvalidDataException("The shelter area catalog is empty.");
            return new ShelterAreaCatalog(noobIds, cells, fogs, taskCosts);
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException
                                              or KeyNotFoundException or ArgumentException
                                              or IndexOutOfRangeException)
        {
            throw new InvalidDataException("The shelter area catalog has an unsupported shape.", exception);
        }
    }

    /// <summary>
    /// Whether a building may cover the tile. An unknown NoobId leaves only the
    /// castle-level gate, so the server stays the judge of fog.
    /// </summary>
    public bool IsCellOpen(int x, int y, uint noobId, uint castleLevel, IReadOnlySet<uint> recordedGuides)
    {
        if (!_cells.TryGetValue((x, y), out var cell) || castleLevel < cell.Unlock)
            return false;

        var noobIndex = Array.IndexOf(_noobIds, noobId);
        if (noobIndex < 0)
            return true;

        var fogId = cell.Fogs[noobIndex];
        return fogId is 0 or NoFogGate || IsFogOpen(fogId, recordedGuides);
    }

    /// <summary>
    /// The next fog area of this NoobId whose guide step can be recorded: it is
    /// still closed, its predecessor is open and it was not refused before.
    /// </summary>
    public ShelterFog? NextFogToOpen(
        uint noobId, IReadOnlySet<uint> recordedGuides, Func<uint, bool> isRefused)
    {
        var noobIndex = Array.IndexOf(_noobIds, noobId);
        if (noobIndex < 0)
            return null;

        return _cells.Values
            .Select(cell => cell.Fogs[noobIndex])
            .Distinct()
            .Order()
            .Select(fogId => _fogs.GetValueOrDefault(fogId))
            .FirstOrDefault(fog =>
                fog is { GuideStep: > 0 } &&
                !IsFogOpen(fog.Id, recordedGuides) &&
                !isRefused(fog.GuideStep) &&
                (fog.LastFog == 0 || IsFogOpen(fog.LastFog, recordedGuides)));
    }

    /// <summary>Whether the catalog has fog gates for this NoobId; false means fog automation cannot pick a step.</summary>
    public bool KnowsNoobId(uint noobId) => Array.IndexOf(_noobIds, noobId) >= 0;

    /// <summary>The resources a city task charges before it can be claimed, or null when it is free.</summary>
    public IReadOnlyList<CityResourceRequirement>? CostOf(uint taskId) => _taskCosts.GetValueOrDefault(taskId);

    private bool IsFogOpen(uint fogId, IReadOnlySet<uint> recordedGuides) =>
        _fogs.TryGetValue(fogId, out var fog) &&
        (fog.AutoUnlock != 0 || recordedGuides.Contains(fog.GuideStep));
}
