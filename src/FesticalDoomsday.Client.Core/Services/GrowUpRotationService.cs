namespace FesticalDoomsday.Client.Services;

/// <summary>Snapshot of the rotation for status texts.</summary>
public readonly record struct GrowUpRotationStatus(
    bool Enabled,
    int BatchNumber,
    int BatchCount,
    int ActiveAccounts,
    int BatchSize,
    int Minutes);

/// <summary>
/// Power-saving rotation "Стройка + Тренировка" without a window: all accounts of the group sleep
/// (GrowUP and training off; they stay connected, so farm and alliance help keep running), then one batch at a time gets
/// GrowUP and automatic training for the batch interval. Used by the Telegram bot and headless mode.
/// The desktop window runs the same planner on its own account objects.
/// </summary>
public sealed class GrowUpRotationService : IDisposable
{
    public const int MaxBatchSize = 100;
    public const int MaxMinutes = 1440;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>Gap between waking accounts of one batch: 2-3 s, so their start packets do not land together.</summary>
    private const int WakeStaggerMinMilliseconds = 2000;
    private const int WakeStaggerJitterMilliseconds = 1000;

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
    private int _stepIndex;
    private int _batchNumber;
    private int _batchCount;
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

    /// <summary>Whether any account of the rotation scope is still in the account list.</summary>
    public bool HasMembers
    {
        get
        {
            lock (_lock)
                return Members().Count > 0;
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

    public GrowUpRotationStatus Status
    {
        get
        {
            lock (_lock)
                return new GrowUpRotationStatus(_enabled, _enabled ? _batchNumber : 0, _batchCount,
                    _active.Count, _batchSize, _minutes);
        }
    }

    /// <summary>
    /// Starts the rotation. <paramref name="scope"/> limits it to the given capture paths; null means all accounts.
    /// Every account of the scope is put to sleep first (GrowUP and training off), then the first batch wakes.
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
            _stepIndex = 0;
            _enabled = true;
            _active.Clear();

            var sleeping = 0;
            foreach (var path in Queue())
            {
                if (SendSleep(path))
                    sleeping++;
            }

            _log?.Invoke($"Build + training rotation started: {sleeping} accounts asleep, batch {_batchSize}, {_minutes} min.");
            Step();
        }
    }

    /// <summary>
    /// Changes batch size and interval of a running rotation. The current batch keeps its timer;
    /// the new values take effect on the next batch switch.
    /// </summary>
    public void UpdateBatchSettings(int batchSize, int minutes)
    {
        lock (_lock)
        {
            _batchSize = Math.Clamp(batchSize, 1, MaxBatchSize);
            _minutes = Math.Clamp(minutes, 1, MaxMinutes);
        }
    }

    /// <summary>Stops the rotation; GrowUP and training are turned off on every account of the scope, all of which stay connected. Returns how many accounts were stopped.</summary>
    public int Stop()
    {
        lock (_lock)
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            var members = Members();
            _enabled = false;
            _scope = null;
            _cursor = 0;
            _batchNumber = 0;
            _batchCount = 0;

            var stopped = 0;
            foreach (var path in members)
            {
                _backend.TrySend(KeepOnlineCommand(path, false));
                if (_backend.IsConnected(path) && SendSleep(path))
                    stopped++;
            }

            _active.Clear();
            _log?.Invoke($"Build + training rotation stopped: {stopped} accounts asleep.");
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
        foreach (var path in Members())
            _backend.TrySend(KeepOnlineCommand(path, true));
        var queue = Queue();
        var plan = GrowUpRotationPlanner.PlanStep(queue, _cursor, _batchSize, _stepIndex, _active.ToList(),
            StringComparer.OrdinalIgnoreCase);
        _cursor = plan.NextCursor;
        _stepIndex++;
        _batchNumber = plan.BatchNumber;
        _batchCount = plan.BatchCount;

        foreach (var path in plan.ToSleep)
        {
            if (!_backend.IsConnected(path) || SendSleep(path))
                _active.Remove(path);
        }

        var wakeAttempts = 0;
        foreach (var path in plan.ToWake)
        {
            if (wakeAttempts++ > 0)
                Thread.Sleep(WakeStaggerMinMilliseconds + Random.Shared.Next(WakeStaggerJitterMilliseconds));
            if (SendWake(path))
                _active.Add(path);
        }

        if (plan.Batch.Count == 0)
        {
            _batchNumber = 0;
            _log?.Invoke("Build + training rotation: no connected accounts in scope, checking again in 1 minute.");
            _timer.Change(RetryDelay, Timeout.InfiniteTimeSpan);
            return;
        }

        _log?.Invoke($"Build + training rotation: batch {_batchNumber} of {_batchCount}, {_active.Count} accounts awake, next switch in {_minutes} min.");
        _timer.Change(TimeSpan.FromMinutes(_minutes), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Sleep: GrowUP and training off; farm and alliance help are not touched.</summary>
    private bool SendSleep(string path)
    {
        var growUpStopped = _backend.TrySend(StopCommand(path));
        var trainingStopped = _backend.TrySend(TrainingStopCommand(path));
        return growUpStopped || trainingStopped;
    }

    private bool SendWake(string path)
    {
        var growUpStarted = _backend.TrySend(RotationStartCommand(path));
        var trainingStarted = _backend.TrySend(TrainingStartCommand(path));
        return growUpStarted || trainingStarted;
    }

    /// <summary>Every account of the scope, connected or not.</summary>
    private IReadOnlyList<string> Members() => _loadAccounts()
        .Where(path => _scope is null || _scope.Contains(path))
        .ToList();

    private IReadOnlyList<string> Queue() => Members()
        .Where(_backend.IsConnected)
        .ToList();

    public static object StartCommand(string path) => new
    {
        action = "growup_start",
        account = path,
        mode = "city",
        use_bag_resources = false
    };

    /// <summary>GrowUP for an active rotation batch: spends bag resources without asking.</summary>
    public static object RotationStartCommand(string path) => new
    {
        action = "growup_start",
        account = path,
        mode = "city",
        use_bag_resources = true,
        rotation_window = true
    };

    public static object StopCommand(string path) => new
    {
        action = "growup_stop",
        account = path
    };

    /// <summary>Keeps the account connected for the rotation: the farm's Auto Disconnect stays off while enabled.</summary>
    public static object KeepOnlineCommand(string path, bool enabled) => new
    {
        action = "rotation_keep_online",
        account = path,
        enabled
    };

    public static object TrainingStartCommand(string path) => new
    {
        action = "training_start",
        account = path,
        count = 0
    };

    public static object TrainingStopCommand(string path) => new
    {
        action = "training_stop",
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
