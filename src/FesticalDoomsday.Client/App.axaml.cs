using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FesticalDoomsday.Client.Views;

namespace FesticalDoomsday.Client;

/// <summary>The Avalonia application: it owns the palette, the styles and the window.</summary>
public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        Dispatcher.UIThread.UnhandledException += (_, eventArgs) =>
        {
            if (eventArgs.Exception is InvalidOperationException exception &&
                exception.Message.Contains("Invalid Arrange rectangle", StringComparison.OrdinalIgnoreCase))
            {
                Program.WriteDiagnostic("Avalonia.Dispatcher.UnhandledException",
                    $"Handled known layout exception to keep the UI alive: {exception}");
                eventArgs.Handled = true;
                return;
            }

            Program.WriteCrash(eventArgs.Exception, "Avalonia.Dispatcher.UnhandledException");
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindow = new MainWindow();
            desktop.MainWindow = mainWindow;

            if (OperatingSystem.IsWindows() && !Program.IsWebView2RuntimeInstalled())
            {
                mainWindow.Opened += async (_, _) =>
                {
                    var forceInstall = Environment.GetCommandLineArgs().Any(arg =>
                        string.Equals(arg, "--install-webview2", StringComparison.OrdinalIgnoreCase));
                    var installWindow = new WebView2InstallWindow(forceInstall);
                    await installWindow.ShowDialog(mainWindow);
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
