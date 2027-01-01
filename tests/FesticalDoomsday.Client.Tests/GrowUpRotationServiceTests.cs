using System.Text.Json;
using FesticalDoomsday.Client.Services;

namespace FesticalDoomsday.Client.Tests;

public class GrowUpRotationServiceTests
{
    [Fact]
    public void Start_KeepsScopeOnlineWithoutDisconnecting()
    {
        var backend = new RecordingBackend("a", "b", "c");
        using var rotation = new GrowUpRotationService(backend, () => backend.Accounts);

        rotation.Start(null, 1, 10);

        Assert.DoesNotContain(backend.Sent, command => ActionOf(command) == "disconnect");
        Assert.Equal(3, backend.Sent.Count(command =>
            ActionOf(command) == "rotation_keep_online" && command.GetProperty("enabled").GetBoolean()));
    }

    [Fact]
    public void Stop_TurnsOnlyBuildAndTrainingOffAndKeepsAccountsOnline()
    {
        var backend = new RecordingBackend("a", "b", "c");
        using var rotation = new GrowUpRotationService(backend, () => backend.Accounts);
        rotation.Start(null, 1, 10);
        backend.Sent.Clear();

        rotation.Stop();

        Assert.DoesNotContain(backend.Sent, command => ActionOf(command) == "disconnect");
        Assert.DoesNotContain(backend.Sent, command => ActionOf(command) is "growup_start" or "training_start");
        Assert.Equal(3, backend.Sent.Count(command => ActionOf(command) == "growup_stop"));
        Assert.Equal(3, backend.Sent.Count(command => ActionOf(command) == "training_stop"));
        Assert.Equal(3, backend.Sent.Count(command =>
            ActionOf(command) == "rotation_keep_online" && !command.GetProperty("enabled").GetBoolean()));
    }

    private static string ActionOf(JsonElement command) => command.GetProperty("action").GetString() ?? string.Empty;

    private sealed class RecordingBackend : ITelegramControlBackend
    {
        public RecordingBackend(params string[] accounts) => Accounts = accounts;

        public IReadOnlyList<string> Accounts { get; }

        public List<JsonElement> Sent { get; } = [];

        public event Action<string>? AccountConnected
        {
            add { }
            remove { }
        }

        public bool TrySend(object command)
        {
            Sent.Add(JsonSerializer.SerializeToElement(command));
            return true;
        }

        public bool IsConnected(string account) => true;
    }
}
