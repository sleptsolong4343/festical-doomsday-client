using FesticalDoomsday.Client.Models;

namespace FesticalDoomsday.Client.Services;

public sealed record TelegramGroupRow(string Key, string Title);

public static class TelegramGroupCatalog
{
    public const string AllAccountsKey = "*";
    private const string AllAccountsTitle = "All accounts";
    private const string NoGroupTitle = "No Group";

    /// <summary>
    /// Mirrors the client sidebar: "All accounts", then account groups, then alliances.
    /// </summary>
    public static IReadOnlyList<TelegramGroupRow> Rows(IEnumerable<AccountSession> accounts)
    {
        var sessions = accounts.ToList();
        var rows = new List<TelegramGroupRow> { new(AllAccountsKey, AllAccountsTitle) };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AllAccountsKey };

        var groupNames = sessions
            .Select(session => session.AccountGroupDisplay)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name == NoGroupTitle ? 0 : 1)
            .ThenBy(name => name, StringComparer.OrdinalIgnoreCase);
        var allianceNames = sessions
            .Where(session => session.InGuild && !string.IsNullOrWhiteSpace(session.GuildName))
            .Select(session => session.GuildName.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);

        foreach (var name in groupNames.Concat(allianceNames))
        {
            if (seen.Add(name))
                rows.Add(new TelegramGroupRow(name, name));
        }
        return rows;
    }

    public static bool Matches(AccountSession session, string group) =>
        group == AllAccountsKey ||
        string.Equals(session.AccountGroupDisplay, group, StringComparison.OrdinalIgnoreCase) ||
        (session.InGuild && !string.IsNullOrWhiteSpace(session.GuildName) &&
         string.Equals(session.GuildName.Trim(), group, StringComparison.OrdinalIgnoreCase));

    public static List<long> ParseIds(string text)
    {
        var ids = new List<long>();
        foreach (var value in text.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!long.TryParse(value, out var id) || id <= 0)
                throw new ArgumentException($"'{value}' is not a positive Telegram user ID.");
            ids.Add(id);
        }
        return ids.Distinct().ToList();
    }

    public static string FormatIds(IEnumerable<long> ids) => string.Join(", ", ids);

    public static Dictionary<string, List<long>> BuildAssignments(
        IEnumerable<(TelegramGroupRow Row, string Text)> fields,
        IReadOnlyDictionary<string, List<long>> existing)
    {
        var listed = fields.ToList();
        var listedKeys = listed.Select(field => field.Row.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);

        // Keep assignments for groups that are not shown right now, so they are not lost on save.
        foreach (var pair in existing.Where(pair => !listedKeys.Contains(pair.Key)))
            result[pair.Key] = pair.Value.ToList();

        foreach (var (row, text) in listed)
        {
            List<long> ids;
            try
            {
                ids = ParseIds(text);
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"Group '{row.Title}': {exception.Message}", exception);
            }
            if (ids.Count > 0)
                result[row.Key] = ids;
        }
        return result;
    }
}
