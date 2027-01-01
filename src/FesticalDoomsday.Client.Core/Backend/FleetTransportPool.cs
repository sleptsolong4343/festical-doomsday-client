namespace FesticalDoomsday.Client.Backend;

/// <summary>
/// The total of a fleet transfer, shared by all its accounts: every caravan
/// claims a full load, so the total travels in as few trips as possible.
/// A claim that is not delivered goes back for the other accounts.
/// </summary>
public sealed class FleetTransportPool
{
    private readonly object _lock = new();
    private readonly ulong[] _left;
    private readonly ulong[] _inFlight;
    private readonly ulong[] _sent;

    public FleetTransportPool(IReadOnlyList<ulong> totals)
    {
        _left = totals.ToArray();
        _inFlight = new ulong[_left.Length];
        _sent = new ulong[_left.Length];
    }

    public ulong Claim(int resource, ulong capacity)
    {
        lock (_lock)
        {
            var amount = Math.Min(_left[resource], capacity);
            _left[resource] -= amount;
            _inFlight[resource] += amount;
            return amount;
        }
    }

    public void Release(int resource, ulong amount)
    {
        lock (_lock)
        {
            _inFlight[resource] -= amount;
            _left[resource] += amount;
        }
    }

    public void Confirm(int resource, ulong amount)
    {
        lock (_lock)
        {
            _inFlight[resource] -= amount;
            _sent[resource] += amount;
        }
    }

    public void Forfeit(int resource, ulong amount)
    {
        lock (_lock)
            _inFlight[resource] -= amount;
    }

    public bool HasLeft(int resource)
    {
        lock (_lock)
            return _left[resource] > 0;
    }

    /// <summary>Nothing of these resources is left to claim and no claim can come back.</summary>
    public bool IsDrained(IEnumerable<int> resources)
    {
        lock (_lock)
            return resources.All(resource => _left[resource] == 0 && _inFlight[resource] == 0);
    }

    public ulong[] Sent
    {
        get
        {
            lock (_lock)
                return _sent.ToArray();
        }
    }
}
