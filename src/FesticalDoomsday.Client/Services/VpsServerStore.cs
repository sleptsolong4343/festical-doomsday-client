using System.Text.Json;
using FesticalDoomsday.Client.Models;

namespace FesticalDoomsday.Client.Services;

/// <summary>
/// Persists the VPS server profiles to a JSON file next to the client executable.
/// Written atomically (temporary file + move). Kept outside "App Data" on purpose:
/// that folder is uploaded to the servers, and this file holds the credentials of every server.
/// </summary>
public sealed class VpsServerStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly object _lock = new();
    private readonly string _path;

    public VpsServerStore(string? path = null)
    {
        _path = path ?? DefaultPath;
    }

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "vps-servers.json");

    /// <exception cref="InvalidDataException">The file exists but is not a valid profile list.</exception>
    public List<VpsServerProfile> Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_path))
                return [];
            try
            {
                var profiles = JsonSerializer.Deserialize<List<VpsServerProfile>>(File.ReadAllText(_path), JsonOptions);
                return (profiles ?? []).Where(profile => profile is not null).ToList();
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("The VPS server list is not valid JSON: " + exception.Message, exception);
            }
        }
    }

    public void Save(IEnumerable<VpsServerProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var copy = profiles.Select(profile => profile.Copy()).ToList();
        lock (_lock)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(copy, JsonOptions));
                File.Move(temp, _path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
        }
    }
}
