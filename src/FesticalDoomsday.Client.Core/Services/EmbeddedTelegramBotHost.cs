using Microsoft.Extensions.Logging.Abstractions;

namespace FesticalDoomsday.Client.Services;

public sealed class EmbeddedTelegramBotHost : IDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly BackendBridgeTelegramBackend _backend;
    private readonly EventHub _events = new();
    private readonly AccountStore _accounts;
    private TelegramControlBotService? _service;
    private bool _disposed;

    public EmbeddedTelegramBotHost(BackendBridge bridge, string accountRegistryPath, string settingsPath)
    {
        Settings = new TelegramControlSettingsStore(settingsPath);
        _accounts = new AccountStore(accountRegistryPath);
        _backend = new BackendBridgeTelegramBackend(bridge, _events);
    }

    public TelegramControlSettingsStore Settings { get; }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_service is not null)
            {
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _service.StopAsync(stopTimeout.Token);
                _service.Dispose();
            }

            _service = new TelegramControlBotService(
                Settings, _accounts, _backend, _events, NullLogger<TelegramControlBotService>.Instance);
            await _service.StartAsync(CancellationToken.None);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public void Dispose()
    {
        _lifecycle.Wait();
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_service is not null)
            {
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    _service.StopAsync(stopTimeout.Token).GetAwaiter().GetResult();
                }
                finally
                {
                    _service.Dispose();
                    _service = null;
                }
            }
            _backend.Dispose();
        }
        finally
        {
            _lifecycle.Release();
            _lifecycle.Dispose();
        }
    }
}
