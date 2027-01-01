namespace FesticalDoomsday.Client.Services;

public interface ITelegramControlBackend
{
    /// <summary>Raised with the account path each time an account comes online.</summary>
    event Action<string>? AccountConnected;

    bool TrySend(object command);
    bool IsConnected(string account);
}
