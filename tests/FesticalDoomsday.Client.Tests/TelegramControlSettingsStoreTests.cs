using System.IO;
using FesticalDoomsday.Client.Services;

namespace FesticalDoomsday.Client.Tests;

public sealed class TelegramControlSettingsStoreTests
{
    [Fact]
    public void Save_WritesConfigurationAndReloadsItFromTheSpecifiedClientFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "telegram-settings-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "App Data", "telegram-control.json");
        try
        {
            var store = new TelegramControlSettingsStore(path);
            store.Save(new TelegramControlConfiguration
            {
                BotToken = "test-token",
                SuperAdminIds = [123456789],
                GroupManagerIds = new Dictionary<string, List<long>>
                {
                    ["Farm"] = [987654321]
                }
            });

            var loaded = new TelegramControlSettingsStore(path).Current;

            Assert.True(File.Exists(path));
            Assert.Equal("test-token", loaded.BotToken);
            Assert.Equal(new long[] { 123456789L }, loaded.SuperAdminIds);
            Assert.Equal(new long[] { 987654321L }, loaded.GroupManagerIds["Farm"]);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task EmbeddedHost_CanRestartWithoutAnHttpApiServer()
    {
        var directory = Path.Combine(Path.GetTempPath(), "telegram-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var bridge = BackendBridge.CreateForLines(_ => { });
        bridge.Start();
        try
        {
            using var host = new EmbeddedTelegramBotHost(
                bridge,
                Path.Combine(directory, "accounts.json"),
                Path.Combine(directory, "App Data", "telegram-control.json"));

            await host.RestartAsync();
            host.Settings.Save(new TelegramControlConfiguration());
            await host.RestartAsync();

            Assert.True(File.Exists(Path.Combine(directory, "App Data", "telegram-control.json")));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
