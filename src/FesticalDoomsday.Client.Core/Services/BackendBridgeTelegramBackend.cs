using System.Text.Json;

namespace FesticalDoomsday.Client.Services;

public sealed class BackendBridgeTelegramBackend : ITelegramControlBackend, IDisposable
{
    private readonly BackendBridge _bridge;
    private readonly EventHub _events;
    private readonly object _lock = new();
    private readonly Dictionary<string, bool> _connected = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private bool _disposed;

    public event Action<string>? AccountConnected;

    public BackendBridgeTelegramBackend(BackendBridge bridge, EventHub events)
    {
        _bridge = bridge;
        _events = events;
        _bridge.OutputReceived += HandleOutput;
    }

    public bool TrySend(object command)
    {
        if (_disposed || !_bridge.IsRunning)
            return false;
        try
        {
            _bridge.Send(command);
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    public bool IsConnected(string account)
    {
        lock (_lock)
            return _connected.TryGetValue(account, out var connected) && connected;
    }

    private void HandleOutput(string line)
    {
        _events.Publish(line);
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "connection" ||
                !root.TryGetProperty("account", out var accountElement) || accountElement.ValueKind != JsonValueKind.String)
                return;
            var account = accountElement.GetString();
            if (string.IsNullOrWhiteSpace(account))
                return;
            var connected = root.TryGetProperty("connected", out var connectedElement) && connectedElement.ValueKind == JsonValueKind.True;
            lock (_lock)
                _connected[account] = connected;
            if (connected)
                AccountConnected?.Invoke(account);
        }
        catch (JsonException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _bridge.OutputReceived -= HandleOutput;
        lock (_lock)
            _connected.Clear();
    }
}
