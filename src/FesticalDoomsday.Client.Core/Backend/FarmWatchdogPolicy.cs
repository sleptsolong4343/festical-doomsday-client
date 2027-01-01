namespace FesticalDoomsday.Client.Backend;

public enum FarmWatchdogAction
{
    None,
    RefreshState,
    Reconnect
}

public sealed class FarmWatchdogPolicy
{
    public static readonly TimeSpan LowMarchesThreshold = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan RefreshConfirmationWindow = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan StuckBeforeReconnect = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ReconnectCooldown = TimeSpan.FromMinutes(40);
    public static readonly TimeSpan RefusedDispatchHold = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan StallBeforeRestart = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan FruitlessRestartCooldown = TimeSpan.FromHours(2);
    private static readonly TimeSpan QueueErrorWindow = TimeSpan.FromMinutes(2);
    private const int QueueErrorsBeforeRefresh = 3;
    private const int FruitlessRestartsBeforeBackoff = 2;

    private readonly Queue<DateTime> _queueErrors = new();
    private DateTime? _freeMarchSinceUtc;
    private int _restartsSinceFilled;
    private DateTime? _underTargetSinceUtc;
    private DateTime? _refreshCompletedAtUtc;
    private DateTime? _lastReconnectAtUtc;
    private DateTime _heldUntilUtc = DateTime.MinValue;
    private bool _refreshRequested;
    private bool _reconnectRequested;

    public void RecordQueueError(DateTime nowUtc)
    {
        PruneQueueErrors(nowUtc);
        _queueErrors.Enqueue(nowUtc);
    }

    /// <summary>The server refused a march for a reason a reconnect cannot fix (technology, level, formation).</summary>
    public void RecordRefusedDispatch(DateTime nowUtc)
    {
        _heldUntilUtc = nowUtc + RefusedDispatchHold;
        ResetObservation();
    }

    public FarmWatchdogAction Evaluate(DateTime nowUtc, bool eligible, int activeMarches)
    {
        PruneQueueErrors(nowUtc);
        if (!eligible || activeMarches >= 3 || nowUtc < _heldUntilUtc)
        {
            ResetObservation();
            return FarmWatchdogAction.None;
        }

        if (_lastReconnectAtUtc is { } lastReconnect &&
            nowUtc - lastReconnect < ReconnectCooldown)
        {
            ResetObservation();
            return FarmWatchdogAction.None;
        }

        _underTargetSinceUtc ??= nowUtc;
        if (_refreshRequested)
        {
            if (_refreshCompletedAtUtc is not { } refreshedAt ||
                nowUtc - refreshedAt < RefreshConfirmationWindow ||
                nowUtc - _underTargetSinceUtc.Value < StuckBeforeReconnect)
                return FarmWatchdogAction.None;

            if (_reconnectRequested)
                return FarmWatchdogAction.None;
            _reconnectRequested = true;
            return FarmWatchdogAction.Reconnect;
        }

        if (nowUtc - _underTargetSinceUtc.Value < LowMarchesThreshold &&
            _queueErrors.Count < QueueErrorsBeforeRefresh)
            return FarmWatchdogAction.None;

        _refreshRequested = true;
        return FarmWatchdogAction.RefreshState;
    }

    public void MarkRefreshCompleted(DateTime nowUtc)
    {
        if (_refreshRequested)
            _refreshCompletedAtUtc = nowUtc;
    }

    /// <summary>
    /// A march slot stayed empty although the account has an army for it. Unlike
    /// <see cref="Evaluate"/>, refusals do not hold this back: a new session clears them.
    /// </summary>
    public bool IsStalled(DateTime nowUtc, bool eligible, bool hasFreeMarch)
    {
        if (!eligible || !hasFreeMarch)
        {
            _freeMarchSinceUtc = null;
            if (eligible)
                _restartsSinceFilled = 0;
            return false;
        }

        _freeMarchSinceUtc ??= nowUtc;
        var cooldown = _restartsSinceFilled >= FruitlessRestartsBeforeBackoff
            ? FruitlessRestartCooldown
            : ReconnectCooldown;
        return nowUtc - _freeMarchSinceUtc.Value >= StallBeforeRestart &&
               (_lastReconnectAtUtc is not { } lastReconnect || nowUtc - lastReconnect >= cooldown);
    }

    public void RecordAcceptedMarch() => _freeMarchSinceUtc = null;

    public void ResetStall() => _freeMarchSinceUtc = null;

    /// <summary>The fleet is busy restarting another account; ask again later.</summary>
    public void DeferReconnect() => _reconnectRequested = false;

    public void MarkRestartQueued(DateTime nowUtc)
    {
        _restartsSinceFilled++;
        _freeMarchSinceUtc = null;
        MarkReconnectStarted(nowUtc);
    }

    public void MarkReconnectStarted(DateTime nowUtc)
    {
        _lastReconnectAtUtc = nowUtc;
        ResetObservation();
    }

    public void Reset()
    {
        ResetObservation();
        _queueErrors.Clear();
        _lastReconnectAtUtc = null;
        _heldUntilUtc = DateTime.MinValue;
        _freeMarchSinceUtc = null;
        _restartsSinceFilled = 0;
    }

    private void PruneQueueErrors(DateTime nowUtc)
    {
        while (_queueErrors.TryPeek(out var recordedAt) && nowUtc - recordedAt > QueueErrorWindow)
            _queueErrors.Dequeue();
    }

    private void ResetObservation()
    {
        _underTargetSinceUtc = null;
        _refreshCompletedAtUtc = null;
        _refreshRequested = false;
        _reconnectRequested = false;
        _queueErrors.Clear();
    }
}

/// <summary>Lets the fleet restart stalled farms one account at a time.</summary>
public sealed class FarmRestartPacer
{
    public static readonly TimeSpan Spacing = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private DateTime _nextUtc = DateTime.MinValue;

    public bool TryTake(DateTime nowUtc)
    {
        lock (_lock)
        {
            if (nowUtc < _nextUtc)
                return false;
            _nextUtc = nowUtc + Spacing;
            return true;
        }
    }
}
