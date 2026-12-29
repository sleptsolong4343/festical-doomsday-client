namespace FesticalDoomsday.Client.Services;

public interface ITelegramControlBackend
{
    bool TrySend(object command);
    bool IsConnected(string account);
}
