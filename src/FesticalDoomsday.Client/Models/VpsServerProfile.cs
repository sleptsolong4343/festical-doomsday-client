namespace FesticalDoomsday.Client.Models;

/// <summary>
/// One Linux VPS the Windows client can deploy account groups to over SSH/SFTP.
/// Stored in plain JSON next to the client executable.
/// </summary>
public sealed class VpsServerProfile
{
    public string Name { get; set; } = "VPS";
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string User { get; set; } = "ubuntu";
    public string Password { get; set; } = string.Empty;
    public string KeyPath { get; set; } = string.Empty;
    public string BotDirectory { get; set; } = "~/festical";
    public List<string> Groups { get; set; } = [];

    public VpsServerProfile Copy() => new()
    {
        Name = Name,
        Host = Host,
        Port = Port,
        User = User,
        Password = Password,
        KeyPath = KeyPath,
        BotDirectory = BotDirectory,
        Groups = [.. Groups]
    };
}
