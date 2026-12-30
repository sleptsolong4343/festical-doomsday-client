using System.Text;
using System.Text.Json;
using FesticalDoomsday.Client.Models;
using Renci.SshNet;

namespace FesticalDoomsday.Client.Services;

public sealed record VpsSyncResult(string RemoteDirectory, bool TelegramCopied);

/// <summary>
/// Copies the group-filtered account list and the Telegram settings to a VPS over SFTP.
/// The remote layout mirrors the client: accounts.json in the target folder and
/// telegram-control.json under "App Data".
/// </summary>
public static class VpsSftpSync
{
    private const string AccountsFileName = "accounts.json";
    private const string AppDataFolderName = "App Data";
    private const string TelegramFileName = "telegram-control.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static IReadOnlyList<string> SelectCapturePaths(IEnumerable<AccountSession> accounts, IReadOnlyCollection<string> groups) =>
        accounts
            .Where(account => groups.Any(group => TelegramGroupCatalog.Matches(account, group)))
            .Select(account => account.CapturePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <exception cref="InvalidOperationException">The profile has neither a password nor a private key.</exception>
    public static VpsSyncResult Upload(VpsServerProfile profile, IReadOnlyList<string> capturePaths, string telegramSettingsPath)
    {
        var methods = new List<AuthenticationMethod>();
        if (!string.IsNullOrWhiteSpace(profile.KeyPath))
            methods.Add(new PrivateKeyAuthenticationMethod(profile.User, new PrivateKeyFile(profile.KeyPath)));
        if (!string.IsNullOrEmpty(profile.Password))
            methods.Add(new PasswordAuthenticationMethod(profile.User, profile.Password));
        if (methods.Count == 0)
            throw new InvalidOperationException("Enter a password or a private key path for this server.");

        var accountsJson = JsonSerializer.Serialize(
            new AccountRegistry { CaptureFiles = capturePaths.ToList() },
            JsonOptions);

        using var client = new SftpClient(new ConnectionInfo(profile.Host, profile.Port, profile.User, methods.ToArray()));
        client.Connect();
        try
        {
            var remoteDirectory = ResolveRemoteDirectory(client, profile.BotDirectory);
            EnsureRemoteDirectory(client, remoteDirectory);

            using (var accounts = new MemoryStream(Encoding.UTF8.GetBytes(accountsJson)))
                client.UploadFile(accounts, Combine(remoteDirectory, AccountsFileName), canOverride: true);

            var telegramCopied = File.Exists(telegramSettingsPath);
            if (telegramCopied)
            {
                var appData = Combine(remoteDirectory, AppDataFolderName);
                EnsureRemoteDirectory(client, appData);
                using var telegram = File.OpenRead(telegramSettingsPath);
                client.UploadFile(telegram, Combine(appData, TelegramFileName), canOverride: true);
            }

            return new VpsSyncResult(remoteDirectory, telegramCopied);
        }
        finally
        {
            client.Disconnect();
        }
    }

    /// <summary>"~" is resolved against the SFTP login directory, which is the account's home folder.</summary>
    private static string ResolveRemoteDirectory(SftpClient client, string botDirectory)
    {
        var directory = botDirectory.Trim().Replace('\\', '/');
        if (directory == "~")
            return client.WorkingDirectory;
        if (directory.StartsWith("~/", StringComparison.Ordinal))
            return Combine(client.WorkingDirectory, directory[2..]);
        return directory;
    }

    private static void EnsureRemoteDirectory(SftpClient client, string remoteDirectory)
    {
        var current = remoteDirectory.StartsWith('/') ? "/" : string.Empty;
        foreach (var part in remoteDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Length == 0 ? part : Combine(current, part);
            if (!client.Exists(current))
                client.CreateDirectory(current);
        }
    }

    private static string Combine(string directory, string name) =>
        directory.TrimEnd('/') + "/" + name.TrimStart('/');
}
