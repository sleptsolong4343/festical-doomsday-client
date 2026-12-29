using FesticalDoomsday.Client.Services;
using FesticalDoomsday.Client.Models;
using FesticalDoomsday.Client.Updates;
using System.IO;
using System.Text.Json;

namespace FesticalDoomsday.Client.Tests;

public class AccountStoreTests
{
    [Fact]
    public void Save_AndLoad_PreserveRememberedCapturePaths()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var registryPath = Path.Combine(directory, "accounts.json");
        var capturePath = Path.Combine(directory, "account.json");
        try
        {
            var store = new AccountStore(registryPath);
            store.Save([new AccountSession(capturePath)]);

            Assert.Equal([capturePath], store.Load());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Validate_AcceptsCaptureDerivedAccountJson()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {
                  "device_id": "0123456789abcdef",
                  "ls_request": {
                    "account": 123,
                    "web_session": "session",
                    "udid": "udid",
                    "login_server": "server.example:11030"
                  }
                }
                """);

            AccountStore.Validate(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Load_CorruptRegistryIsQuarantinedNotSilentlyOverwritten()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var registryPath = Path.Combine(directory, "accounts.json");
        var capturePath = Path.Combine(directory, "account.json");
        try
        {
            File.WriteAllText(registryPath, "{ this is not json");
            var store = new AccountStore(registryPath);

            Assert.Empty(store.Load());
            // The corrupt file was set aside with its content intact...
            var quarantined = Directory.GetFiles(directory, "accounts.json.corrupt-*");
            Assert.Single(quarantined);
            Assert.Contains("not json", File.ReadAllText(quarantined[0]));

            // ...so the next save starts a fresh registry instead of losing it.
            store.Save([new AccountSession(capturePath)]);
            Assert.Equal([capturePath], new AccountStore(registryPath).Load());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Validate_RejectsNonObjectRootAsInvalidData()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """[1, 2, 3]""");
            Assert.Throws<InvalidDataException>(() => AccountStore.Validate(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ItemCatalog_LoadsEmbeddedUsableResourceItems()
    {
        var food = ItemCatalog.Find(10000);
        Assert.NotNull(food);
        Assert.Equal("food", food.Resource);
        Assert.Equal(1000UL, food.Amount);
        Assert.True(food.Usable);

        var oil = ItemCatalog.Find(29060);
        Assert.NotNull(oil);
        Assert.Equal("oil", oil.Resource);
        Assert.Equal(1_000_000UL, oil.Amount);
    }

    [Fact]
    public void AutoFarmPlanStore_CorruptFileIsQuarantinedAndOtherPlansSurviveSave()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var planPath = Path.Combine(directory, "autofarm.json");
        try
        {
            File.WriteAllText(planPath, """{"plans": BROKEN""");
            var store = new AutoFarmPlanStore(planPath);
            var settings = new AutoFarmSettings { Enabled = true };
            settings.Slots[0].Hero1 = 1018;
            settings.Slots[0].Hero2 = 1013;
            settings.Slots[0].TroopCount = 42;

            store.Save(Path.Combine(directory, "a.json"), settings);

            Assert.Single(Directory.GetFiles(directory, "autofarm.json.corrupt-*"));
            var reloaded = new AutoFarmSettings();
            Assert.True(new AutoFarmPlanStore(planPath).LoadInto(Path.Combine(directory, "a.json"), reloaded));
            Assert.True(reloaded.Enabled);
            Assert.Equal(1018UL, reloaded.Slots[0].Hero1);
            Assert.Equal(1013UL, reloaded.Slots[0].Hero2);
            Assert.Equal(0UL, reloaded.Slots[0].TroopCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void OpcodeUpdateSettingsStore_CorruptSettingsAreRepairedOnSave()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var settingsPath = Path.Combine(directory, "settings.json");
        try
        {
            File.WriteAllText(settingsPath, "not json at all");
            var store = new OpcodeUpdateSettingsStore(settingsPath);

            var result = store.Save(new OpcodeUpdateSettings(@"C:\Games\DLS"));

            Assert.True(result.Succeeded);
            Assert.Single(Directory.GetFiles(directory, "settings.json.corrupt-*"));
            Assert.Equal(@"C:\Games\DLS", new OpcodeUpdateSettingsStore(settingsPath).Load().GamePath);
            using var document = JsonDocument.Parse(File.ReadAllText(settingsPath));
            Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Validate_RejectsJsonWithoutRequiredSessionFields()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{ "ls_request": { "account": 123 } }""");

            Assert.Throws<InvalidDataException>(() => AccountStore.Validate(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AppLog_SaveGiftCollect_PersistsFlagAndPreservesOtherKeys()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            File.WriteAllText(settingsPath,
                """{"log_level":"debug","opcode_game_path":"C:\\Games\\DLS"}""");
            AppLog.Load(Path.Combine(directory, "accounts.json"));

            AppLog.SaveGiftCollect(true);

            Assert.True(AppLog.GiftCollectEnabled);
            using var document = JsonDocument.Parse(File.ReadAllText(settingsPath));
            Assert.True(document.RootElement.GetProperty("gift_collect_enabled").GetBoolean());
            Assert.Equal("debug", document.RootElement.GetProperty("log_level").GetString());
            Assert.Equal(@"C:\Games\DLS", document.RootElement.GetProperty("opcode_game_path").GetString());
        }
        finally
        {
            AppLog.SaveGiftCollect(false);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AppLog_SaveAllianceTech_PersistsFlagAndPreservesOtherKeys()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            File.WriteAllText(settingsPath,
                """{"gift_collect_enabled":true,"opcode_game_path":"C:\\Games\\DLS"}""");
            AppLog.Load(Path.Combine(directory, "accounts.json"));

            AppLog.SaveAllianceTech(true);

            Assert.True(AppLog.AllianceTechEnabled);
            using var document = JsonDocument.Parse(File.ReadAllText(settingsPath));
            Assert.True(document.RootElement.GetProperty("alliance_tech_enabled").GetBoolean());
            Assert.True(document.RootElement.GetProperty("gift_collect_enabled").GetBoolean());
            Assert.Equal(@"C:\Games\DLS", document.RootElement.GetProperty("opcode_game_path").GetString());
        }
        finally
        {
            AppLog.SaveAllianceTech(false);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AppLog_SaveGiftCollect_WhenSettingsFileIsLocked_DoesNotThrow()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            File.WriteAllText(settingsPath, "{}");
            AppLog.Load(Path.Combine(directory, "accounts.json"));
            using (new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var exception = Record.Exception(() => AppLog.SaveGiftCollect(true));
                Assert.Null(exception);
            }
        }
        finally
        {
            AppLog.SaveGiftCollect(false);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AppLog_SaveAllianceTech_WhenSettingsFileIsLocked_DoesNotThrow()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            File.WriteAllText(settingsPath, "{}");
            AppLog.Load(Path.Combine(directory, "accounts.json"));
            using (new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var exception = Record.Exception(() => AppLog.SaveAllianceTech(true));
                Assert.Null(exception);
            }
        }
        finally
        {
            AppLog.SaveAllianceTech(false);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AccountSession_PerAccountAutomation_PersistsAndReloads()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var capturePath = Path.Combine(directory, "account.json");
        try
        {
            File.WriteAllText(capturePath, "{}");
            var account = new AccountSession(capturePath)
            {
                AllianceHelpMode = "instant",
                BountyAutoEnabled = true,
                RefineryAutoEnabled = true
            };

            var reloaded = new AccountSession(capturePath);

            Assert.Equal("instant", reloaded.AllianceHelpMode);
            Assert.True(reloaded.BountyAutoEnabled);
            Assert.True(reloaded.RefineryAutoEnabled);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AutoFarmPlanStore_LegacyTroopCountIsClearedButHeroPairIsPreserved()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var planPath = Path.Combine(directory, "autofarm.json");
        var accountPath = Path.Combine(directory, "account.json");
        try
        {
            var accountKey = AutoFarmPlanStore.KeyFor(accountPath);
            File.WriteAllText(planPath, System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1,
                plans = new Dictionary<string, object>
                {
                    [accountKey] = new
                    {
                        enabled = true,
                        slots = new[]
                        {
                            new
                            {
                                index = 0, enabled = true, resource = 1, node_level = 7,
                                hero1 = 1018, hero2 = 1013, vehicle_id = 0,
                                troop_id = 113, troop_count = 11000, target_percent = 60
                            }
                        }
                    }
                }
            }));

            var settings = new AutoFarmSettings();
            Assert.True(new AutoFarmPlanStore(planPath).LoadInto(accountKey, settings));

            Assert.Equal(1018UL, settings.Slots[0].Hero1);
            Assert.Equal(1013UL, settings.Slots[0].Hero2);
            Assert.Equal(0u, settings.Slots[0].TroopId);
            Assert.Equal(0UL, settings.Slots[0].TroopCount);
            Assert.Equal(100, settings.Slots[0].TargetPercent);

            var store = new AutoFarmPlanStore(planPath);
            store.Save(accountKey, settings);
            using var document = JsonDocument.Parse(File.ReadAllText(planPath));
            var storedSlot = document.RootElement.GetProperty("plans").GetProperty(accountKey)
                .GetProperty("slots")[0];
            Assert.Equal(0, storedSlot.GetProperty("troop_count").GetInt32());
            Assert.Equal(0, storedSlot.GetProperty("troop_id").GetInt32());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AutoFarmPlanStore_SaveAndLoad_PreservesEnabled()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var planPath = Path.Combine(directory, "autofarm.json");
        var key = Path.Combine(directory, "a.json");
        try
        {
            var store = new AutoFarmPlanStore(planPath);
            store.Save(key, new AutoFarmSettings { Enabled = true });

            var reloaded = new AutoFarmSettings();
            Assert.True(store.LoadInto(key, reloaded));
            Assert.True(reloaded.Enabled);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AutoFarmPlanStore_SaveAndLoad_PreservesAutoDisconnectNextFarm()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var planPath = Path.Combine(directory, "autofarm.json");
        try
        {
            var key = Path.Combine(directory, "a.json");
            var store = new AutoFarmPlanStore(planPath);
            store.Save(key, new AutoFarmSettings { AutoDisconnectNextFarm = true });

            var reloaded = new AutoFarmSettings();
            Assert.True(new AutoFarmPlanStore(planPath).LoadInto(key, reloaded));
            Assert.True(reloaded.AutoDisconnectNextFarm);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
