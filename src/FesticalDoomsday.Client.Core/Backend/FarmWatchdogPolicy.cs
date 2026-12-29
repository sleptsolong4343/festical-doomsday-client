namespace FesticalDoomsday.Client.Backend;

public enum FarmWatchdogAction
{
    None,
    RefreshState,
    Reconnect
}

public sealed class FarmWatchdogPolicy
{
    public static readonly TimeSpan LowMarchesThreshold = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan RefreshConfirmationWindow = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan ReconnectCooldown = TimeSpan.FromMinutes(40);
    private static readonly TimeSpan QueueErrorWindow = TimeSpan.FromMinutes(2);
    private const int QueueErrorsBeforeRefresh = 3;

    private readonly Queue<DateTime> _queueErrors = new();
    private DateTime? _underTargetSinceUtc;
    private DateTime? _refreshCompletedAtUtc;
    private DateTime? _lastReconnectAtUtc;
    private bool _refreshRequested;
    private bool _reconnectRequested;

    public void RecordQueueError(DateTime nowUtc)
    {
        PruneQueueErrors(nowUtc);
        _queueErrors.Enqueue(nowUtc);
    }

    public FarmWatchdogAction Evaluate(DateTime nowUtc, bool eligible, int activeMarches)
    {
        PruneQueueErrors(nowUtc);
        if (!eligible || activeMarches >= 3)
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
                nowUtc - refreshedAt < RefreshConfirmationWindow)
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

    public void MarkReconnectStarted(DateTime nowUtc)
    {
        if (_reconnectRequested)
            _lastReconnectAtUtc = nowUtc;
        ResetObservation();
    }

    public void Reset()
    {
        ResetObservation();
        _queueErrors.Clear();
        _lastReconnectAtUtc = null;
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
