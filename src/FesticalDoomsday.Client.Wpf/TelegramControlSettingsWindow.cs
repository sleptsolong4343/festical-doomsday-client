using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FesticalDoomsday.Client.Models;
using FesticalDoomsday.Client.Services;

namespace FesticalDoomsday.Client.Wpf;

public sealed class TelegramControlSettingsWindow : Window
{
    private readonly TelegramControlSettingsStore _settingsStore;
    private readonly Func<Task> _restartBot;
    private readonly TextBox _botToken = new() { ToolTip = "Leave empty to keep the saved token" };
    private readonly TextBox _superAdmins = new() { ToolTip = "Telegram user IDs separated by commas" };
    private readonly List<(TelegramGroupRow Row, TextBox Field)> _groupFields = [];
    private readonly CheckBox _disableBot = new() { Content = "Disable the Telegram bot", Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };

    public TelegramControlSettingsWindow(TelegramControlSettingsStore settingsStore, Func<Task> restartBot, IEnumerable<AccountSession> accounts)
    {
        _settingsStore = settingsStore;
        _restartBot = restartBot;
        Title = "Telegram bot settings";
        Width = 560;
        Height = 700;
        MinWidth = 460;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(16, 26, 23));
        Foreground = Brushes.White;

        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(new TextBlock { Text = "Telegram management bot", FontSize = 20,
            FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 8) });
        AddField(content, "Bot token", _botToken);
        content.Children.Add(_disableBot);
        AddField(content, "SuperAdmin Telegram user IDs (comma-separated)", _superAdmins);
        AddField(content, "Group managers (Telegram user IDs, comma-separated)", BuildGroupRows(accounts));
        content.Children.Add(_status);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var load = new Button { Content = "Load from file", MinWidth = 130, Margin = new Thickness(0, 0, 8, 0) };
        load.Click += (_, _) => LoadSettings();
        var save = new Button { Content = "Save settings", MinWidth = 120, Margin = new Thickness(0, 0, 8, 0) };
        save.Click += async (_, _) => await SaveSettings();
        var close = new Button { Content = "Close", MinWidth = 80 };
        close.Click += (_, _) => Close();
        buttons.Children.Add(load);
        buttons.Children.Add(save);
        buttons.Children.Add(close);
        content.Children.Add(buttons);
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content };
        LoadSettings();
    }

    private static void AddField(Panel panel, string label, UIElement field)
    {
        panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 7, 0, 3) });
        panel.Children.Add(field);
    }

    private StackPanel BuildGroupRows(IEnumerable<AccountSession> accounts)
    {
        var panel = new StackPanel();
        foreach (var row in TelegramGroupCatalog.Rows(accounts))
        {
            var field = new TextBox { ToolTip = "123456, 789012", Margin = new Thickness(0, 2, 0, 2) };
            _groupFields.Add((row, field));

            var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            var title = new TextBlock
            {
                Text = row.Title,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            Grid.SetColumn(field, 1);
            grid.Children.Add(title);
            grid.Children.Add(field);
            panel.Children.Add(grid);
        }
        return panel;
    }

    private void LoadSettings()
    {
        try
        {
            var configuration = _settingsStore.Current;
            _superAdmins.Text = string.Join(",", configuration.SuperAdminIds);
            foreach (var (row, field) in _groupFields)
                field.Text = configuration.GroupManagerIds.TryGetValue(row.Key, out var ids)
                    ? TelegramGroupCatalog.FormatIds(ids)
                    : string.Empty;
            _status.Text = string.IsNullOrWhiteSpace(configuration.BotToken)
                ? "Settings loaded from the client App Data folder. No bot token is saved."
                : "Settings loaded from the client App Data folder. Leave the token empty to keep it.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _status.Text = "Could not load local Telegram settings: " + exception.Message;
        }
    }

    private async Task SaveSettings()
    {
        try
        {
            var configuration = _settingsStore.Current;
            configuration.SuperAdminIds = TelegramGroupCatalog.ParseIds(_superAdmins.Text);
            configuration.GroupManagerIds = TelegramGroupCatalog.BuildAssignments(
                _groupFields.Select(item => (Row: item.Row, Text: item.Field.Text)),
                configuration.GroupManagerIds);
            if (_disableBot.IsChecked == true)
                configuration.BotToken = string.Empty;
            else if (!string.IsNullOrWhiteSpace(_botToken.Text))
                configuration.BotToken = _botToken.Text.Trim();
            _settingsStore.Save(configuration);
            await _restartBot();
            _botToken.Clear();
            _status.Text = $"Settings saved to {TelegramControlSettingsStore.ClientAppDataPath}. Telegram bot restarted in the client.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        {
            _status.Text = "Could not save local Telegram settings: " + exception.Message;
        }
    }

    }
