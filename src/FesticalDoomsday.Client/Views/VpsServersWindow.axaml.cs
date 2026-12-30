using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FesticalDoomsday.Client.Models;
using FesticalDoomsday.Client.Services;

namespace FesticalDoomsday.Client.Views;

public partial class VpsServersWindow : Window
{
    private const int DefaultSshPort = 22;
    private const string DefaultBotDirectory = "~/festical";

    private readonly IReadOnlyList<AccountSession> _accounts;
    private readonly VpsServerStore _store = new();
    private readonly ObservableCollection<VpsServerProfile> _servers = new();
    private readonly List<(CheckBox Box, string Key)> _groupChecks = [];
    private VpsServerProfile? _selected;
    private bool _restoringSelection;

    public VpsServersWindow(IEnumerable<AccountSession> accounts)
    {
        InitializeComponent();
        _accounts = accounts.ToList();

        foreach (var row in TelegramGroupCatalog.Rows(_accounts))
        {
            var box = new CheckBox { Content = row.Title };
            _groupChecks.Add((box, row.Key));
            GroupPanel.Children.Add(box);
        }

        ServerList.ItemsSource = _servers;
        ServerList.SelectionChanged += ServerList_SelectionChanged;
        try
        {
            foreach (var profile in _store.Load())
                _servers.Add(profile);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowStatus("Could not load the server list: " + exception.Message);
        }

        LoadForm(null);
        if (_servers.Count > 0)
            ServerList.SelectedIndex = 0;

        AddServerButton.Click += AddServerButton_Click;
        RemoveServerButton.Click += RemoveServerButton_Click;
        SaveButton.Click += SaveButton_Click;
        SyncButton.Click += SyncButton_Click;
        CloseButton.Click += (_, _) => Close();
    }

    private void ServerList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_restoringSelection)
            return;

        if (!TryCommitForm(out var error))
        {
            // Keep the invalid profile selected so the user can fix the field.
            ShowStatus(error);
            _restoringSelection = true;
            ServerList.SelectedItem = _selected;
            _restoringSelection = false;
            return;
        }

        _selected = ServerList.SelectedItem as VpsServerProfile;
        LoadForm(_selected);
    }

    private void AddServerButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!TryCommitForm(out var error))
        {
            ShowStatus(error);
            return;
        }

        var profile = new VpsServerProfile { Name = "VPS " + (_servers.Count + 1).ToString(CultureInfo.InvariantCulture) };
        _servers.Add(profile);
        ServerList.SelectedItem = profile;
    }

    private void RemoveServerButton_Click(object? sender, RoutedEventArgs e)
    {
        var profile = _selected;
        if (profile is null)
            return;

        // Drop the selection first so the form is not committed back into a removed profile.
        _selected = null;
        _servers.Remove(profile);
        ShowStatus("Removed the server from the list. Press Save list to keep the change.");
    }

    private void SaveButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!TryCommitForm(out var error))
        {
            ShowStatus(error);
            return;
        }

        try
        {
            _store.Save(_servers);
            ShowStatus($"Saved {_servers.Count} server(s) to {VpsServerStore.DefaultPath}.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus("Save failed: " + exception.Message);
        }
    }

    private async void SyncButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!TryCommitForm(out var error))
        {
            ShowStatus(error);
            return;
        }

        var profile = _selected;
        if (profile is null)
        {
            ShowStatus("Select a server first.");
            return;
        }
        if (string.IsNullOrWhiteSpace(profile.Host) || string.IsNullOrWhiteSpace(profile.User))
        {
            ShowStatus("Enter the host and user for this server.");
            return;
        }
        if (profile.Groups.Count == 0)
        {
            ShowStatus("Tick at least one group to sync.");
            return;
        }

        var capturePaths = VpsSftpSync.SelectCapturePaths(_accounts, profile.Groups);
        if (capturePaths.Count == 0)
        {
            ShowStatus("No accounts match the selected groups.");
            return;
        }

        var snapshot = profile.Copy();
        var telegramSettingsPath = TelegramControlSettingsStore.ClientAppDataPath;
        SetBusy(true);
        ShowStatus($"Syncing {capturePaths.Count} account(s) to {snapshot.Host}...");
        try
        {
            var result = await Task.Run(() => VpsSftpSync.Upload(snapshot, capturePaths, telegramSettingsPath));
            var telegramNote = result.TelegramCopied
                ? "Telegram settings copied."
                : "Telegram settings file not found, skipped.";
            ShowStatus($"Synced {capturePaths.Count} account(s) to {snapshot.Host}:{result.RemoteDirectory}. {telegramNote}");
        }
        catch (Exception exception)
        {
            ShowStatus("Sync failed: " + exception.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Copies the form fields into the selected profile. Returns false with a message when a field is invalid.</summary>
    private bool TryCommitForm(out string error)
    {
        error = string.Empty;
        var profile = _selected;
        if (profile is null)
            return true;

        if (!int.TryParse(PortBox.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
        {
            error = "Port must be a number from 1 to 65535.";
            return false;
        }

        profile.Name = NonEmpty(NameBox.Text, "VPS");
        profile.Host = HostBox.Text?.Trim() ?? string.Empty;
        profile.Port = port;
        profile.User = UserBox.Text?.Trim() ?? string.Empty;
        profile.Password = PasswordBox.Text ?? string.Empty;
        profile.KeyPath = KeyPathBox.Text?.Trim() ?? string.Empty;
        profile.BotDirectory = NonEmpty(BotDirectoryBox.Text, DefaultBotDirectory);
        profile.Groups = _groupChecks
            .Where(check => check.Box.IsChecked == true)
            .Select(check => check.Key)
            .ToList();
        return true;
    }

    private void LoadForm(VpsServerProfile? profile)
    {
        FormPanel.IsEnabled = profile is not null;
        NameBox.Text = profile?.Name ?? string.Empty;
        HostBox.Text = profile?.Host ?? string.Empty;
        PortBox.Text = (profile?.Port ?? DefaultSshPort).ToString(CultureInfo.InvariantCulture);
        UserBox.Text = profile?.User ?? string.Empty;
        PasswordBox.Text = profile?.Password ?? string.Empty;
        KeyPathBox.Text = profile?.KeyPath ?? string.Empty;
        BotDirectoryBox.Text = profile?.BotDirectory ?? string.Empty;
        foreach (var (box, key) in _groupChecks)
            box.IsChecked = profile is not null && profile.Groups.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    private void SetBusy(bool busy)
    {
        SyncButton.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy;
        RemoveServerButton.IsEnabled = !busy;
        AddServerButton.IsEnabled = !busy;
    }

    private void ShowStatus(string message) => StatusText.Text = message;

    private static string NonEmpty(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
