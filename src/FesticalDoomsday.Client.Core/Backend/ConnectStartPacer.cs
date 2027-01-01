namespace FesticalDoomsday.Client.Backend;

/// <summary>
/// Spaces the session starts of the whole fleet, so that logins that share the
/// connect queue do not all hit the CPU and the servers at the same moment.
/// </summary>
internal sealed class ConnectStartPacer
{
    public const double MinGapSeconds = 1.5;
    public const double MaxGapSeconds = 2.0;

    private readonly object _lock = new();
    private double _nextStart = double.MinValue;

    /// <summary>Reserves the next start time, on the caller's monotonic clock.</summary>
    public double Reserve(double now)
    {
        lock (_lock)
        {
            var start = Math.Max(now, _nextStart);
            _nextStart = start + MinGapSeconds + Random.Shared.NextDouble() * (MaxGapSeconds - MinGapSeconds);
            return start;
        }
    }
}
