namespace FesticalDoomsday.Client.Services;

/// <summary>
/// GrowUP rotation without a window: runs connected accounts in batches, one batch at a time,
/// so that a small number of accounts can work at once. Used by the Telegram bot and headless mode.
/// The desktop window keeps its own copy of the same algorithm.
/// </summary>
public sealed class GrowUpRotationService : IDisposable
{
    public const int MaxBatchSize = 100;
    public const int MaxMinutes = 1440;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    private readonly ITelegramControlBackend _backend;
    private readonly Func<IReadOnlyList<string>> _loadAccounts;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private readonly System.Threading.Timer _timer;
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _scope;
    private bool _enabled;
    private bool _disposed;
    private int _cursor;
    private int _batchSize = GrowUpRotationPlanner.DefaultBatchSize;
    private int _minutes = GrowUpRotationPlanner.DefaultBatchMinutes;

    public GrowUpRotationService(
        ITelegramControlBackend backend,
        Func<IReadOnlyList<string>> loadAccounts,
        Action<string>? log = null)
    {
        _backend = backend;
        _loadAccounts = loadAccounts;
        _log = log;
        _timer = new System.Threading.Timer(_ => OnTimer(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public bool IsEnabled
    {
        get
        {
            lock (_lock)
                return _enabled;
        }
    }

    public int BatchSize
    {
        get
        {
            lock (_lock)
                return _batchSize;
        }
    }

    public int Minutes
    {
        get
        {
            lock (_lock)
                return _minutes;
        }
    }

    /// <summary>
    /// Starts the rotation. <paramref name="scope"/> limits it to the given capture paths; null means all accounts.
    /// Accounts of the queue are stopped first, then the first batch starts right away.
    /// </summary>
    public void Start(IReadOnlyList<string>? scope, int batchSize, int minutes)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            _scope = scope is { Count: > 0 }
                ? new HashSet<string>(scope, StringComparer.OrdinalIgnoreCase)
                : null;
            _batchSize = Math.Clamp(batchSize, 1, MaxBatchSize);
            _minutes = Math.Clamp(minutes, 1, MaxMinutes);
            _cursor = 0;
            _enabled = true;

            var stopped = 0;
            foreach (var path in Queue())
            {
                if (_backend.TrySend(StopCommand(path)))
                    stopped++;
            }

            _log?.Invoke($"GrowUP rotation started: {stopped} stopped, batch {_batchSize}, {_minutes} min.");
            Step();
        }
    }

    /// <summary>Stops the rotation and every GrowUP it started. Returns how many accounts were stopped.</summary>
    public int Stop()
    {
        lock (_lock)
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            _enabled = false;
            _scope = null;
            _cursor = 0;

            var stopped = 0;
            foreach (var path in _active)
            {
                if (_backend.IsConnected(path) && _backend.TrySend(StopCommand(path)))
                    stopped++;
            }

            _active.Clear();
            _log?.Invoke($"GrowUP rotation stopped: {stopped} stopped.");
            return stopped;
        }
    }

    private void OnTimer()
    {
        try
        {
            lock (_lock)
                Step();
        }
        catch (Exception exception)
        {
            // A timer callback that throws would take the whole process down; retry in a minute instead.
            _log?.Invoke($"GrowUP rotation error: {exception.GetType().Name}: {exception.Message}");
            lock (_lock)
            {
                if (_enabled && !_disposed)
                    _timer.Change(RetryDelay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void Step()
    {
        if (!_enabled || _disposed)
            return;

        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        var queue = Queue();
        var batch = GrowUpRotationPlanner.NextBatch(queue, _cursor, _batchSize, out var nextCursor);
        _cursor = nextCursor;

        var batchSet = new HashSet<string>(batch, StringComparer.OrdinalIgnoreCase);
        foreach (var path in _active.ToList())
        {
            if (batchSet.Contains(path))
                continue;

            if (!_backend.IsConnected(path) || _backend.TrySend(StopCommand(path)))
                _active.Remove(path);
        }

        foreach (var path in batch)
        {
            if (_active.Contains(path))
                continue;

            if (_backend.TrySend(StartCommand(path)))
                _active.Add(path);
        }

        if (batch.Count == 0)
        {
            _log?.Invoke("GrowUP rotation: no connected accounts in scope, checking again in 1 minute.");
            _timer.Change(RetryDelay, Timeout.InfiniteTimeSpan);
            return;
        }

        _log?.Invoke($"GrowUP rotation batch: {_active.Count} of {queue.Count} connected accounts running, next switch in {_minutes} min.");
        _timer.Change(TimeSpan.FromMinutes(_minutes), Timeout.InfiniteTimeSpan);
    }

    private IReadOnlyList<string> Queue()
    {
        var all = _loadAccounts();
        return all
            .Where(path => _scope is null || _scope.Contains(path))
            .Where(_backend.IsConnected)
            .ToList();
    }

    public static object StartCommand(string path) => new
    {
        action = "growup_start",
        account = path,
        mode = "city",
        research = true,
        heroes = true,
        use_bag_resources = false
    };

    public static object StopCommand(string path) => new
    {
        action = "growup_stop",
        account = path
    };

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _enabled = false;
        }

        _timer.Dispose();
    }
}
