using System.Text.Json;
using System.Text.Json.Serialization;

namespace FesticalDoomsday.Client.Services;

public sealed class TelegramControlConfiguration
{
    public string BotToken { get; set; } = string.Empty;
    public List<long> SuperAdminIds { get; set; } = [];
    public Dictionary<string, List<long>> GroupManagerIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int RotationBatchSize { get; set; } = GrowUpRotationPlanner.DefaultBatchSize;
    public int RotationBatchMinutes { get; set; } = GrowUpRotationPlanner.DefaultBatchMinutes;
    /// <summary>The account group picked last; headless mode connects it. Empty or "*" means all.</summary>
    public string LastSelectedGroup { get; set; } = string.Empty;

    public void Validate()
    {
        if (BotToken.Length > 256)
            throw new ArgumentException("BotToken is too long.");
        if (RotationBatchSize is < 1 or > GrowUpRotationService.MaxBatchSize)
            throw new ArgumentException("Rotation batch size is out of range.");
        if (RotationBatchMinutes is < 1 or > GrowUpRotationService.MaxMinutes)
            throw new ArgumentException("Rotation batch minutes are out of range.");
        if (SuperAdminIds.Any(id => id <= 0))
            throw new ArgumentException("Telegram user IDs must be positive integers.");
        if (GroupManagerIds.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 100))
            throw new ArgumentException("Group names must contain 1 to 100 characters.");
        if (GroupManagerIds.Values.SelectMany(ids => ids).Any(id => id <= 0))
            throw new ArgumentException("Telegram user IDs must be positive integers.");
    }

    public TelegramControlConfiguration Copy() => new()
    {
        BotToken = BotToken,
        RotationBatchSize = RotationBatchSize,
        RotationBatchMinutes = RotationBatchMinutes,
        LastSelectedGroup = LastSelectedGroup ?? string.Empty,
        SuperAdminIds = SuperAdminIds.Distinct().ToList(),
        GroupManagerIds = GroupManagerIds
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key))
            .ToDictionary(pair => pair.Key.Trim(), pair => pair.Value.Distinct().ToList(), StringComparer.OrdinalIgnoreCase)
    };
}

public sealed class TelegramControlSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _lock = new();
    private readonly string _path;
    private TelegramControlConfiguration _configuration;

    public static string ClientAppDataPath => Path.Combine(AppContext.BaseDirectory, "App Data", "telegram-control.json");

    public TelegramControlSettingsStore(string? path = null)
    {
        _path = path ?? Path.Combine(AppContext.BaseDirectory, "telegram-control.json");
        _configuration = Load();
    }

    public TelegramControlConfiguration Current
    {
        get
        {
            lock (_lock)
                return _configuration.Copy();
        }
    }

    public void RememberGroup(string group)
    {
        lock (_lock)
        {
            if (string.Equals(_configuration.LastSelectedGroup, group, StringComparison.Ordinal))
                return;
            var configuration = _configuration.Copy();
            configuration.LastSelectedGroup = group;
            Save(configuration);
        }
    }

    public void Save(TelegramControlConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.Validate();
        var copy = configuration.Copy();
        lock (_lock)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                WriteSettingsFile(temp, JsonSerializer.Serialize(copy, JsonOptions));
                File.Move(temp, _path, overwrite: true);
                _configuration = copy;
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
        }
    }

    private static void WriteSettingsFile(string path, string contents)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(contents);
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    private TelegramControlConfiguration Load()
    {
        if (!File.Exists(_path))
            return new TelegramControlConfiguration();
        try
        {
            var configuration = JsonSerializer.Deserialize<TelegramControlConfiguration>(File.ReadAllText(_path), JsonOptions)
                                ?? throw new InvalidDataException("Telegram settings must be a JSON object.");
            configuration.Validate();
            return configuration.Copy();
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            throw new InvalidDataException($"Telegram settings file '{_path}' is invalid: {exception.Message}", exception);
        }
    }
}
