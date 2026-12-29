using FesticalDoomsday.Client.Models;
using FesticalDoomsday.Client.Services;

namespace FesticalDoomsday.Client.Backend;

public sealed record AutoFarmComposition(ulong HeroId, ulong Hero2Id, uint TroopId, ulong TroopCount)
{
    public IReadOnlyList<AutoFarmTroopStack> Troops { get; init; } = [];
}

public static class AutoFarmCompositionPlanner
{
    private static readonly HashSet<ulong> GathererHeroIds =
        [1002, 1013, 1014, 1016, 1018, 1024, 1034, 1064, 1069, 1070];
    private static readonly HashSet<string> GathererHeroNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Charlie", "Norah", "Peter", "Peter Karelin", "Capt. Russell", "Captain Russell",
        "Liam McFadden", "Gwon Hana", "Cynthia Calamity", "Peggy", "Jeremy", "Major Jeremy",
        "Mei", "Martin"
    };

    private static bool IsGatheringTag(string? value) =>
        value?.Contains("gather", StringComparison.OrdinalIgnoreCase) == true;

    public static bool IsGatherer(HeroRecord hero)
    {
        var definition = hero.Id is > 0 and <= uint.MaxValue
            ? FarmCatalog.Hero((uint)hero.Id)
            : null;
        return GathererHeroIds.Contains(hero.Id) ||
               (FarmNameBook.Hero(hero.Id) is { } name && GathererHeroNames.Contains(name)) ||
               IsGatheringTag(definition?.Specialization) ||
               IsGatheringTag(definition?.Specialty) ||
               IsGatheringTag(definition?.Talent) ||
               IsGatheringTag(definition?.TalentTag) ||
               (definition?.Tags.Any(IsGatheringTag) ?? false) ||
               (definition?.TalentTags.Any(IsGatheringTag) ?? false);
    }

    public static bool IsEngineerOrSiege(uint troopId)
    {
        var definition = FarmCatalog.Troop(troopId);
        var name = FarmNameBook.Troop(troopId);
        return definition?.Type == FarmCatalog.VehicleType ||
               name?.Contains("engineer", StringComparison.OrdinalIgnoreCase) == true ||
               name?.Contains("siege", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static uint HeroQuality(HeroRecord hero) =>
        hero.Id is > 0 and <= uint.MaxValue ? FarmCatalog.Hero((uint)hero.Id)?.Quality ?? 0 : 0;

    public static AutoFarmComposition? Select(
        IEnumerable<HeroRecord> heroes,
        IEnumerable<TroopRecord> troops,
        IReadOnlySet<ulong> unavailableHeroes,
        IReadOnlyDictionary<uint, ulong> reservedTroops,
        ulong maxTroopCount,
        ulong remainingResource,
        int targetPercent = 100,
        int maxHeroes = 2,
        bool reserveGatherersForOtherMarchLeaders = false,
        ulong preferredHero1 = 0,
        ulong preferredHero2 = 0)
    {
        if (maxTroopCount == 0 || remainingResource == 0 ||
            (preferredHero1 != 0 && preferredHero1 == preferredHero2))
            return null;

        var availableHeroes = heroes
            .Where(candidate => candidate.Id != 0 && candidate.Level > 0 &&
                                !unavailableHeroes.Contains(candidate.Id))
            .ToArray();
        var requestedAssistant = preferredHero2 != 0
            ? availableHeroes.FirstOrDefault(candidate => candidate.Id == preferredHero2)
            : null;
        if (preferredHero2 != 0 && requestedAssistant is null)
            return null;
        var availableGatherers = availableHeroes
            .Where(candidate => candidate.Id != preferredHero2)
            .Where(IsGatherer)
            .OrderByDescending(candidate => candidate.Level)
            .ThenByDescending(HeroQuality)
            .ThenByDescending(candidate => candidate.BattlePower)
            .ThenByDescending(candidate => candidate.Star)
            .ThenBy(candidate => candidate.Id)
            .ToArray();
        var fallbackHeroes = availableHeroes
            .Where(candidate => candidate.Id != preferredHero1 && candidate.Id != preferredHero2)
            .OrderByDescending(candidate => candidate.Level)
            .ThenByDescending(HeroQuality)
            .ThenByDescending(candidate => candidate.BattlePower)
            .ThenByDescending(candidate => candidate.Star)
            .ThenBy(candidate => candidate.Id)
            .ToArray();
        var heroLimit = Math.Clamp(maxHeroes, 1, 2);
        var selectedHeroes = new List<HeroRecord>(heroLimit);
        if (preferredHero1 != 0)
        {
            var leader = availableHeroes.FirstOrDefault(candidate => candidate.Id == preferredHero1);
            if (leader is null)
                return null;
            selectedHeroes.Add(leader);
        }
        else
        {
            var leader = availableGatherers.FirstOrDefault() ?? fallbackHeroes.FirstOrDefault();
            if (leader is null)
                return null;
            selectedHeroes.Add(leader);
        }

        if (heroLimit > 1)
        {
            if (requestedAssistant is not null)
            {
                selectedHeroes.Add(requestedAssistant);
            }
            else
            {
                var assistant = availableGatherers
                    .FirstOrDefault(candidate => selectedHeroes.All(selected => selected.Id != candidate.Id));
                // Gatherers first; any other free hero once no gatherer is left.
                if (assistant is null)
                    assistant = fallbackHeroes.FirstOrDefault(candidate => selectedHeroes.All(selected => selected.Id != candidate.Id));
                if (assistant is not null && !reserveGatherersForOtherMarchLeaders)
                    selectedHeroes.Add(assistant);
            }
        }
        if (selectedHeroes.Count == 0)
            return null;

        var fillPercent = (ulong)Math.Clamp(targetPercent, 10, 100);
        var targetLoad = remainingResource / 100 * fillPercent +
                         remainingResource % 100 * fillPercent / 100;
        if (targetLoad == 0)
            return null;

        var candidates = troops
            .Where(candidate => candidate.Id is > 0 and <= uint.MaxValue && candidate.Count > 0)
            .Select(candidate =>
            {
                var troopId = (uint)candidate.Id;
                var definition = FarmCatalog.Troop(troopId);
                var load = FarmCatalog.LoadOf(troopId);
                var reserved = reservedTroops.GetValueOrDefault(troopId);
                return new
                {
                    TroopId = troopId,
                    Count = candidate.Count > reserved ? candidate.Count - reserved : 0,
                    Load = load,
                    Rank = definition?.Rank ?? 0,
                    Speed = definition?.Speed ?? 0,
                    IsEngineerOrSiege = IsEngineerOrSiege(troopId)
                };
            })
            .Where(candidate => candidate.Count > 0 && candidate.Load > 0)
            .OrderByDescending(candidate => candidate.Load)
            .ThenByDescending(candidate => candidate.Rank)
            .ThenByDescending(candidate => candidate.Speed)
            .ThenBy(candidate => candidate.TroopId)
            .ToArray();

        var selectedTroops = new List<AutoFarmTroopStack>();
        var marchCapacityLeft = maxTroopCount;
        var resourceLoadLeft = targetLoad;
        foreach (var candidatesInGroup in new[]
                 {
                     candidates.Where(candidate => candidate.IsEngineerOrSiege),
                     candidates.Where(candidate => !candidate.IsEngineerOrSiege)
                 })
        {
            foreach (var candidate in candidatesInGroup)
            {
                if (marchCapacityLeft == 0 || resourceLoadLeft == 0)
                    break;

                var required = resourceLoadLeft / candidate.Load +
                               (resourceLoadLeft % candidate.Load == 0 ? 0UL : 1UL);
                var count = Math.Min(candidate.Count, Math.Min(marchCapacityLeft, required));
                if (count == 0)
                    continue;

                selectedTroops.Add(new AutoFarmTroopStack(candidate.TroopId, count));
                marchCapacityLeft -= count;
                var carried = count * candidate.Load;
                resourceLoadLeft = carried >= resourceLoadLeft ? 0 : resourceLoadLeft - carried;
            }
        }

        if (selectedTroops.Count == 0)
            return null;

        var primary = selectedTroops[0];
        return new AutoFarmComposition(
            selectedHeroes[0].Id,
            selectedHeroes.Count > 1 ? selectedHeroes[1].Id : 0,
            primary.TroopId,
            primary.Count)
        {
            Troops = selectedTroops
        };
    }
}
