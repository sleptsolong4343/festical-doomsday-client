using System.Text.Json;
using System.Text.Json.Serialization;

namespace FesticalDoomsday.Client.Backend;

public sealed record CityResourceRequirement(uint Type, uint Id, ulong Amount);

public sealed record CityBuildingRequirement(uint BuildingId, uint Level);

public sealed record CityBuildingLevelRule(
    uint BuildingId,
    uint Level,
    uint AbNumber,
    IReadOnlyList<CityResourceRequirement> Resources,
    IReadOnlyList<CityBuildingRequirement> Buildings,
    ulong TimeSeconds,
    string NameKey);

public sealed class CityGrowthCatalog
{
    private readonly Dictionary<(uint BuildingId, uint Level), CityBuildingLevelRule[]> _variants;

    [JsonConstructor]
    public CityGrowthCatalog(
        int schemaVersion,
        IReadOnlyList<CityBuildingLevelRule> rules,
        IReadOnlyDictionary<uint, string> resourceNames)
    {
        if (schemaVersion != 1)
            throw new InvalidDataException($"Unsupported city-growth catalog schema {schemaVersion}.");

        SchemaVersion = schemaVersion;
        Rules = rules ?? throw new InvalidDataException("The city-growth catalog has no rules.");
        ResourceNames = resourceNames ?? throw new InvalidDataException("The city-growth catalog has no resource map.");
        // A short/corrupt catalog entry must surface as InvalidDataException
        // (which GrowUP turns into an actionable stop), not a NullReferenceException
        // from the grouping/validation below.
        foreach (var rule in Rules)
        {
            if (rule is null || rule.Resources is null || rule.Buildings is null ||
                rule.Resources.Any(requirement => requirement is null) ||
                rule.Buildings.Any(requirement => requirement is null))
                throw new InvalidDataException("The city-growth catalog contains an incomplete rule.");
        }
        _variants = new Dictionary<(uint, uint), CityBuildingLevelRule[]>();

        foreach (var group in Rules.GroupBy(rule => (rule.BuildingId, rule.Level)))
        {
            if (group.Key.BuildingId == 0 || group.Key.Level == 0 ||
                group.Any(rule => rule.Resources.Any(requirement => requirement.Amount == 0 || requirement.Id == 0) ||
                                  rule.Buildings.Any(requirement => requirement.BuildingId == 0 || requirement.Level == 0)))
                throw new InvalidDataException("The city-growth catalog contains an invalid rule.");

            var variants = group
                .GroupBy(rule => rule.AbNumber)
                .ToArray();
            if (variants.Any(variant => variant.Count() != 1))
                throw new InvalidDataException("The city-growth catalog contains a duplicate AB variant.");
            _variants.Add(group.Key, variants.Select(variant => variant.Single()).ToArray());
        }

        _maxLevels = _variants.Keys
            .GroupBy(key => key.BuildingId)
            .ToDictionary(group => group.Key, group => group.Max(key => key.Level));
    }

    private readonly Dictionary<uint, uint> _maxLevels;

    public int SchemaVersion { get; }
    public IReadOnlyList<CityBuildingLevelRule> Rules { get; }
    public IReadOnlyDictionary<uint, string> ResourceNames { get; }

    public CityBuildingLevelRule? Find(uint buildingId, uint level, uint? abNumber = null)
    {
        if (!_variants.TryGetValue((buildingId, level), out var variants))
            return null;
        if (abNumber is { } selected)
            return variants.FirstOrDefault(rule => rule.AbNumber == selected);

        // AB 0 is the standard rule set for an ordinary city. Other AB values
        // are mode/event variants and must not make the default GrowUP plan
        // ambiguous when the game has not reported an AB number.
        var standard = variants.FirstOrDefault(rule => rule.AbNumber == 0);
        if (standard is not null)
            return standard;

        var first = variants[0];
        return variants.All(rule => EquivalentRules(first, rule)) ? first : null;
    }

    /// <summary>The highest level the catalog carries for a building (0 when unknown).</summary>
    public uint MaxLevel(uint buildingId) => _maxLevels.GetValueOrDefault(buildingId);

    public bool HasAmbiguousVariants(uint buildingId, uint level) =>
        _variants.TryGetValue((buildingId, level), out var variants) &&
        variants.Length > 1 &&
        variants.Skip(1).Any(rule => !EquivalentRules(variants[0], rule));

    public string ResourceName(uint type, uint id) =>
        type == CityResourceBalances.BaseResourceType && ResourceNames.TryGetValue(id, out var name)
            ? name
            : $"resource type {type} id {id}";

    public static CityGrowthCatalog Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException(
                "City-growth data is missing. Run Update Client with the game's folder to extract it from the installed client.",
                path);

        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<CityGrowthCatalog>(stream, new JsonSerializerOptions
               {
                   PropertyNameCaseInsensitive = true
               })
               ?? throw new InvalidDataException("The city-growth catalog is empty.");
    }

    /// <summary>The catalog refreshed by Update Client from the installed game client.</summary>
    public static string RuntimePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DlsResourceFarm",
        "city_growth_catalog.json");

    public static CityGrowthCatalog LoadDefault()
    {
        if (File.Exists(RuntimePath))
            return Load(RuntimePath);
        using var stream = typeof(CityGrowthCatalog).Assembly.GetManifestResourceStream(
                               "FesticalDoomsday.Client.Assets.city_growth_catalog.json")
                           ?? throw new FileNotFoundException(
                               "City-growth data is missing from the application package.");
        return JsonSerializer.Deserialize<CityGrowthCatalog>(stream, new JsonSerializerOptions
               {
                   PropertyNameCaseInsensitive = true
               })
               ?? throw new InvalidDataException("The embedded city-growth catalog is empty.");
    }

    private static bool EquivalentRules(CityBuildingLevelRule left, CityBuildingLevelRule right) =>
        left.TimeSeconds == right.TimeSeconds &&
        left.Resources.SequenceEqual(right.Resources) &&
        left.Buildings.SequenceEqual(right.Buildings);
}

public sealed record CityResourceBalances(ulong Food, ulong Wood, ulong Steel, ulong Oil)
{
    public const uint BaseResourceType = 1;

    public ulong Get(uint type, uint id) =>
        TryGet(type, id, out var amount) ? amount : 0;

    public bool TryGet(uint type, uint id, out ulong amount)
    {
        if (type != BaseResourceType)
        {
            amount = 0;
            return false;
        }

        switch (id)
        {
            case 2: amount = Oil; return true;
            case 3: amount = Food; return true;
            case 4: amount = Wood; return true;
            case 5: amount = Steel; return true;
            default: amount = 0; return false;
        }
    }
}

public sealed record CityResourceDeficit(uint ResourceType, uint ResourceId, ulong Required, ulong Available);

public sealed record CityGrowthRecommendation(
    ulong BuildingInstanceId,
    uint BuildingId,
    uint CurrentLevel,
    uint NextLevel,
    uint TargetBuildingId,
    uint TargetLevel,
    CityBuildingLevelRule? Rule,
    string Status,
    IReadOnlyList<CityResourceDeficit> ResourceDeficits,
    CityBuildingRequirement? MissingBuilding);

public static class CityGrowthPlanner
{
    public const uint CastleBuildingType = 1000;

    // Headquarters follows the AB5 rule set, where level 3 needs Barricades (1002) at level 2.
    public const uint CastleAbNumber = 5;

    public static CityBuildingLevelRule? FindRule(CityGrowthCatalog catalog, uint buildingId, uint level) =>
        buildingId == CastleBuildingType
            ? catalog.Find(buildingId, level, CastleAbNumber)
            : catalog.Find(buildingId, level);

    // Lookout Tower level 2+ needs item 40170, which only becomes available
    // from Headquarters level 16; below that the tower is skipped.
    public const uint LookoutTowerBuildingType = 1013;
    public const uint LookoutTowerItemType = 2;
    public const uint LookoutTowerItemId = 40170;
    public const uint LookoutTowerMinCastleLevel = 16;

    // Headquarters planning never waits for these buildings, even if a catalog rule lists them. After the server
    // refuses a headquarters upgrade with 5206, the ones the city already has are upgraded in place and never placed.
    // Barracks is #1035 on the server; #1010 is not a city building.
    private static readonly HashSet<uint> CastleIgnoredPrerequisites = [1011, 1015, 1016, 1035];
    public static IReadOnlySet<uint> CastleIgnoredPrerequisiteIds => CastleIgnoredPrerequisites;

    // Decorations (ID 4000 and up) are never built to satisfy a base-building gap, and Ruby (resource type 1, id 1)
    // is not in the balances, so a rule that costs Ruby can never become ready.
    public const uint DecorativeBuildingMinId = 4000;
    public const uint RubyResourceId = 1;

    public static bool IsComplete(CityInfoSnapshot city, CityGrowthCatalog catalog)
    {
        if (city.ErrorCode != 0 || !city.CityKnown || !city.QueueKnown ||
            city.Buildings.Count == 0 || city.Works.Count > 0)
        {
            return false;
        }

        var knownBuildings = city.Buildings
            .Where(building => building.Type != 0 && catalog.MaxLevel(building.Type) > 0)
            .GroupBy(building => building.Type)
            .Select(group => (Type: group.Key, Level: group.Max(building => building.Level)))
            .ToArray();

        return knownBuildings.Length > 0 &&
               knownBuildings.All(building => building.Level >= catalog.MaxLevel(building.Type));
    }

    public static CityGrowthRecommendation? RecommendNext(
        CityInfoSnapshot city,
        CityResourceBalances resources,
        CityGrowthCatalog catalog,
        IReadOnlySet<uint>? temporarilyRejectedBuildingTypes = null)
    {
        if (city.ErrorCode != 0 || !city.CityKnown || city.Buildings.Count == 0)
            return null;

        if (!city.QueueKnown)
        {
            // Without queue state a building may already be upgrading: never
            // recommend it as ready on a guess.
            var focus = city.Buildings.FirstOrDefault(building => building.Type == CastleBuildingType)
                        ?? city.Buildings[0];
            // Saturate instead of wrapping: a (pathological) uint.MaxValue level
            // must not recommend "level 0" as the next target.
            var nextLevel = focus.Level == uint.MaxValue ? focus.Level : focus.Level + 1;
            return Blocked(focus.Type, focus.Level, nextLevel,
                focus.Type, nextLevel, "queue_unknown", null, null);
        }

        var buildings = city.Buildings
            .Where(building => building.Type != 0)
            .GroupBy(building => building.Type)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(building => building.Level).First());
        var activeTypes = city.QueueKnown
            ? city.Works.Select(work => city.Buildings.FirstOrDefault(building => building.Id == work.BuildingId)?.Type)
                .Where(type => type.HasValue)
                .Select(type => type!.Value)
                .ToHashSet()
            : [];
        var targets = buildings.Values
            .Where(building => building.Level < uint.MaxValue &&
                               !activeTypes.Contains(building.Type) &&
                               !(temporarilyRejectedBuildingTypes?.Contains(building.Type) ?? false))
            .OrderBy(building => building.Type == CastleBuildingType ? 0 : 1)
            .ThenBy(building => building.Level)
            .ThenBy(building => building.Type)
            .ToList();

        CityGrowthRecommendation? firstBlocked = null;
        foreach (var target in targets)
        {
            if (IsLookoutTowerSkipped(target.Type, target.Level + 1, buildings, catalog))
                continue;

            var candidate = Resolve(target.Type, target.Level + 1, target.Type, target.Level + 1,
                buildings, activeTypes, resources, catalog, temporarilyRejectedBuildingTypes,
                new HashSet<(uint, uint)>());
            if (candidate is null)
                continue;
            // A building that the server refused (or whose prerequisite was refused)
            // must not hold the plan: the next building still gets its turn.
            if (string.Equals(candidate.Status, "server_blocked", StringComparison.Ordinal))
                continue;
            if (target.Type == CastleBuildingType ||
                string.Equals(candidate.Status, "ready", StringComparison.Ordinal))
                return candidate;
            firstBlocked ??= candidate;
        }

        return firstBlocked;
    }

    public static CityBuildingRequirement? FindMissingBaseBuilding(
        CityInfoSnapshot city,
        CityGrowthCatalog catalog,
        IReadOnlySet<uint>? temporarilyRejectedBuildingTypes = null)
    {
        if (city.ErrorCode != 0 || !city.CityKnown || !city.QueueKnown)
            return null;

        var buildings = city.Buildings
            .Where(building => building.Type != 0)
            .GroupBy(building => building.Type)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(building => building.Level).First());
        var queuedTypes = city.Works
            .Select(work => city.Buildings.FirstOrDefault(building => building.Id == work.BuildingId)?.Type)
            .Where(type => type.HasValue)
            .Select(type => type!.Value)
            .ToHashSet();

        foreach (var buildingId in catalog.Rules
                     .Where(rule => rule.Level == 1)
                     .Select(rule => rule.BuildingId)
                     .Distinct())
        {
            if (buildingId == CastleBuildingType ||
                buildingId >= DecorativeBuildingMinId ||
                buildings.ContainsKey(buildingId) ||
                queuedTypes.Contains(buildingId) ||
                (temporarilyRejectedBuildingTypes?.Contains(buildingId) ?? false) ||
                catalog.HasAmbiguousVariants(buildingId, 1) ||
                IsLookoutTowerSkipped(buildingId, 1, buildings, catalog))
            {
                continue;
            }

            var rule = catalog.Find(buildingId, 1);
            if (rule is null)
                continue;
            if (rule.Resources.Any(requirement =>
                    requirement.Type == CityResourceBalances.BaseResourceType && requirement.Id == RubyResourceId))
                continue;
            if (rule.Buildings.Any(requirement =>
                    !buildings.TryGetValue(requirement.BuildingId, out var prerequisite) ||
                    prerequisite.Level < requirement.Level))
            {
                continue;
            }

            return new CityBuildingRequirement(buildingId, 1);
        }

        return null;
    }

    private static bool IsLookoutTowerSkipped(
        uint buildingId,
        uint nextLevel,
        IReadOnlyDictionary<uint, CityBuildingInfo> buildings,
        CityGrowthCatalog catalog)
    {
        if (buildingId != LookoutTowerBuildingType)
            return false;
        var castleLevel = buildings.TryGetValue(CastleBuildingType, out var castle) ? castle.Level : 0;
        if (castleLevel >= LookoutTowerMinCastleLevel)
            return false;
        var rule = catalog.Find(buildingId, nextLevel);
        return rule is not null &&
               rule.Resources.Any(requirement =>
                   requirement.Type == LookoutTowerItemType && requirement.Id == LookoutTowerItemId);
    }

    private static CityGrowthRecommendation? Resolve(
        uint buildingId,
        uint targetLevel,
        uint rootBuildingId,
        uint rootLevel,
        IReadOnlyDictionary<uint, CityBuildingInfo> buildings,
        IReadOnlySet<uint> activeTypes,
        CityResourceBalances resources,
        CityGrowthCatalog catalog,
        IReadOnlySet<uint>? temporarilyRejectedBuildingTypes,
        HashSet<(uint BuildingId, uint Level)> visiting)
    {
        if (temporarilyRejectedBuildingTypes?.Contains(buildingId) ?? false)
            return Blocked(buildingId, buildings.TryGetValue(buildingId, out var rejected) ? rejected.Level : 0,
                targetLevel, rootBuildingId, rootLevel, "server_blocked", null, null);
        if (!buildings.TryGetValue(buildingId, out var building))
            return Blocked(buildingId, 0, targetLevel, rootBuildingId, rootLevel, "missing_building", null,
                new CityBuildingRequirement(buildingId, targetLevel));
        if (building.Level >= targetLevel)
            return null;
        if (activeTypes.Contains(buildingId))
            return Blocked(buildingId, building.Level, building.Level + 1, rootBuildingId, rootLevel,
                "in_progress", null, null);

        var nextLevel = building.Level + 1;
        if (!visiting.Add((buildingId, nextLevel)))
            return Blocked(buildingId, building.Level, nextLevel, rootBuildingId, rootLevel, "dependency_cycle", null, null);

        var rule = FindRule(catalog, buildingId, nextLevel);
        if (rule is null)
        {
            // Past the catalog maximum the building is simply done: report it
            // as satisfied so one maxed building never blocks the whole loop
            // (a missing rule below the maximum stays a precise blocker).
            if (nextLevel > catalog.MaxLevel(buildingId))
                return null;
            return Blocked(buildingId, building.Level, nextLevel, rootBuildingId, rootLevel,
                catalog.HasAmbiguousVariants(buildingId, nextLevel) ? "ambiguous_rule" : "missing_rule", null, null);
        }

        var prerequisites = buildingId == CastleBuildingType
            ? rule.Buildings.Where(requirement => !CastleIgnoredPrerequisites.Contains(requirement.BuildingId))
            : rule.Buildings;
        foreach (var prerequisite in prerequisites)
        {
            var currentLevel = buildings.TryGetValue(prerequisite.BuildingId, out var requiredBuilding)
                ? requiredBuilding.Level
                : 0;
            if (currentLevel >= prerequisite.Level)
                continue;
            if (temporarilyRejectedBuildingTypes?.Contains(prerequisite.BuildingId) ?? false)
                return Blocked(buildingId, building.Level, nextLevel, rootBuildingId, rootLevel,
                    "server_blocked", null, null);
            if (!buildings.ContainsKey(prerequisite.BuildingId))
                return Blocked(prerequisite.BuildingId, 0, prerequisite.Level, rootBuildingId, rootLevel,
                    "missing_building", null, prerequisite);

            var dependency = Resolve(prerequisite.BuildingId, prerequisite.Level, rootBuildingId, rootLevel,
                buildings, activeTypes, resources, catalog, temporarilyRejectedBuildingTypes, visiting);
            return dependency ?? Blocked(buildingId, building.Level, nextLevel, rootBuildingId, rootLevel,
                "missing_building", rule, prerequisite);
        }

        // Aggregate duplicate (type,id) requirements first: checking each
        // against the full balance would pass 60+60 against a balance of 100.
        var deficits = rule.Resources
            .GroupBy(requirement => (requirement.Type, requirement.Id))
            .Select(group => new CityResourceDeficit(
                group.Key.Type,
                group.Key.Id,
                group.Aggregate(0UL, (sum, requirement) =>
                    sum > ulong.MaxValue - requirement.Amount ? ulong.MaxValue : sum + requirement.Amount),
                resources.Get(group.Key.Type, group.Key.Id)))
            .Where(deficit => deficit.Available < deficit.Required)
            .ToArray();

        return new CityGrowthRecommendation(
            building.Id,
            buildingId,
            building.Level,
            nextLevel,
            rootBuildingId,
            rootLevel,
            rule,
            deficits.Length == 0 ? "ready" : "resources",
            deficits,
            null);
    }

    private static CityGrowthRecommendation Blocked(
        uint buildingId,
        uint currentLevel,
        uint nextLevel,
        uint rootBuildingId,
        uint rootLevel,
        string status,
        CityBuildingLevelRule? rule,
        CityBuildingRequirement? missingBuilding) =>
        new(0, buildingId, currentLevel, nextLevel, rootBuildingId, rootLevel,
            rule, status, [], missingBuilding);
}
