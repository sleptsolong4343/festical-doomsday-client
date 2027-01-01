using System.Runtime.InteropServices;
using Avalonia;
using FesticalDoomsday.Client.Models;
using FesticalDoomsday.Client.Services;
using FesticalDoomsday.Server;
using FesticalDoomsday.Server.Api;
using FesticalDoomsday.Server.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;

namespace FesticalDoomsday.Client;

internal static class Program
{
    private static bool _diagnosticLoggingEnabled;

    [STAThread]
    public static void Main(string[] args)
    {
        var crashLoggingEnabled = args.Any(arg =>
            string.Equals(arg, "--crash-log", StringComparison.OrdinalIgnoreCase));
        var headless = args.Any(arg =>
            string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase));
        _diagnosticLoggingEnabled = crashLoggingEnabled;

        WriteDiagnostic("Startup", $"args={string.Join(" ", args)}; os={RuntimeInformation.OSDescription}; arch={RuntimeInformation.OSArchitecture}; framework={RuntimeInformation.FrameworkDescription}; process={Environment.ProcessPath}; base={AppContext.BaseDirectory}");
        if (!headless)
            WriteWebViewDiagnostics();

        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            WriteCrash(eventArgs.ExceptionObject as Exception, "AppDomain.CurrentDomain.UnhandledException");
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            WriteCrash(eventArgs.Exception, "TaskScheduler.UnobservedTaskException");
            eventArgs.SetObserved();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            WriteDiagnostic("ProcessExit", "Application process exiting.");

        if (headless)
        {
            try
            {
                RunHeadlessAsync().GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                WriteCrash(exception, "Headless");
                throw;
            }
            return;
        }

        var lifetimeArgs = args
            .Where(arg => !string.Equals(arg, "--crash-log", StringComparison.OrdinalIgnoreCase)
                       && !string.Equals(arg, "--install-webview2", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(lifetimeArgs);
        }
        catch (Exception exception)
        {
            WriteCrash(exception, "Program.Main");
            throw;
        }
    }

    /// <summary>
    /// Runs the API server (backend, Telegram control bot and GrowUP rotation) without a window (Linux VPS).
    /// Avalonia is never initialized. Commands are read from stdin; logs go to the console.
    /// </summary>
    private static async Task RunHeadlessAsync()
    {
        var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        using var sigterm = RegisterSigterm(shutdown);

        var session = new BackendBridgeSession();
        session.EventReceived += PrintHeadlessEvent;
        ApiServer? server = null;
        try
        {
            var accounts = new AccountStore(AccountStore.DefaultRegistryPath);
            var settings = new TelegramControlSettingsStore(TelegramControlSettingsStore.ClientAppDataPath);
            server = await ApiServer.StartAsync(ServerSettingsStore.LoadOrCreate().Settings, session, accounts,
                settings, shutdown.Token);
            var backend = server.Services.GetRequiredService<BackendHost>();
            var rotation = server.Services.GetRequiredService<GrowUpRotationService>();
            HeadlessLog($"API server listening on {server.BaseAddress}. " +
                        "Telegram control bot started (it stays idle until BotToken is set).");

            backend.Send(new { action = "auto_connect_set", enabled = true });
            ConnectAccounts(backend, HeadlessGroupAccounts(accounts, settings));
            HeadlessLog("Auto Connect enabled. Type 'help' for commands.");

            await RunHeadlessCommandsAsync(backend, rotation, accounts, settings, shutdown);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            HeadlessLog("Shutting down...");
            if (server is not null)
                await server.DisposeAsync();
            else
                session.Dispose();
            HeadlessLog("Stopped.");
        }
    }

    private static void PrintHeadlessEvent(string line)
    {
        // State snapshots are for a UI; printing them all would only waste CPU and the journal.
        if (line.Contains("\"type\":\"log\"", StringComparison.Ordinal) ||
            line.Contains("\"type\":\"error\"", StringComparison.Ordinal) ||
            line.Contains("\"type\":\"connection\"", StringComparison.Ordinal))
            Console.WriteLine(line);
    }

    private static PosixSignalRegistration? RegisterSigterm(CancellationTokenSource shutdown)
    {
        if (OperatingSystem.IsWindows())
            return null;
        try
        {
            return PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                shutdown.Cancel();
            });
        }
        catch (Exception exception)
        {
            HeadlessLog("SIGTERM handler unavailable: " + exception.Message);
            return null;
        }
    }

    /// <summary>The accounts of the group picked last (Telegram bot or window); all when none was saved.</summary>
    private static IReadOnlyList<string> HeadlessGroupAccounts(AccountStore accounts,
        TelegramControlSettingsStore settings)
    {
        var paths = accounts.Load();
        var group = settings.Current.LastSelectedGroup;
        if (string.IsNullOrEmpty(group) || group == TelegramGroupCatalog.AllAccountsKey)
            return paths;

        var selected = paths.Where(path => TelegramGroupCatalog.Matches(new AccountSession(path), group)).ToList();
        if (selected.Count == 0)
        {
            HeadlessLog($"The saved group '{group}' has no accounts; using all accounts.");
            return paths;
        }

        HeadlessLog($"Saved group '{group}': {selected.Count} of {paths.Count} accounts.");
        return selected;
    }

    private static void ConnectAccounts(BackendHost backend, IReadOnlyList<string> paths)
    {
        // The backend's connect queue spaces the logins out.
        foreach (var path in paths)
        {
            try
            {
                backend.Send(BuildHeadlessConnectCommand(path));
                HeadlessLog($"Connect queued: {Path.GetFileName(path)}");
            }
            catch (Exception exception)
            {
                WriteCrash(exception, "Headless connect");
            }
        }
    }

    private static object BuildHeadlessConnectCommand(string path)
    {
        var session = new AccountSession(path);
        var customServerHost = session.UseCustomServer && !string.IsNullOrWhiteSpace(session.CustomServerHost)
            ? session.CustomServerHost
            : null;
        return new { action = "connect", account = path, capture_path = path, custom_server_host = customServerHost };
    }

    private static async Task RunHeadlessCommandsAsync(BackendHost backend, GrowUpRotationService rotation,
        AccountStore accounts, TelegramControlSettingsStore settings, CancellationTokenSource shutdown)
    {
        var token = shutdown.Token;
        while (!token.IsCancellationRequested)
        {
            var line = await Console.In.ReadLineAsync().WaitAsync(token);
            if (line is null)
            {
                // stdin is closed (for example under systemd): keep running until a signal arrives.
                await Task.Delay(Timeout.Infinite, token);
                return;
            }

            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;

            var argument = parts.Length > 1 ? parts[1].ToLowerInvariant() : string.Empty;
            try
            {
                switch (parts[0].ToLowerInvariant())
                {
                    case "status":
                        PrintHeadlessStatus(backend, rotation, accounts.Load());
                        break;
                    case "connect":
                        ConnectAccounts(backend, HeadlessGroupAccounts(accounts, settings));
                        break;
                    case "disconnect":
                        foreach (var path in accounts.Load())
                            backend.Send(new { action = "disconnect", account = path });
                        HeadlessLog("Disconnect queued for all accounts.");
                        break;
                    case "farm" when argument is "on" or "off":
                        SetHeadlessFarm(backend, accounts.Load(), argument == "on");
                        break;
                    case "rotation" when argument == "on":
                        var configuration = settings.Current;
                        rotation.Start(HeadlessGroupAccounts(accounts, settings), configuration.RotationBatchSize,
                            configuration.RotationBatchMinutes);
                        HeadlessLog("Rotation: Building + Training started.");
                        break;
                    case "rotation" when argument == "off":
                        rotation.Stop();
                        HeadlessLog("Rotation: Building + Training stopped.");
                        break;
                    case "exit":
                    case "quit":
                        shutdown.Cancel();
                        return;
                    case "help":
                        HeadlessLog("Commands: status | connect | disconnect | farm on|off | rotation on|off | exit");
                        break;
                    default:
                        HeadlessLog($"Unknown or incomplete command: {line.Trim()}. Type 'help'.");
                        break;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                WriteCrash(exception, "Headless command");
            }
        }
    }

    private static void PrintHeadlessStatus(BackendHost backend, GrowUpRotationService rotation,
        IReadOnlyList<string> paths)
    {
        var connected = paths.Count(path => backend.IsConnected(path));
        HeadlessLog($"Accounts: {paths.Count}, connected: {connected}, " +
                    $"Rotation: Building + Training: {(rotation.IsEnabled ? "on" : "off")}");
        foreach (var path in paths)
            HeadlessLog($"  {Path.GetFileName(path)}: {(backend.IsConnected(path) ? "connected" : "disconnected")}");
    }

    private static void SetHeadlessFarm(BackendHost backend, IReadOnlyList<string> paths, bool enable)
    {
        var accepted = 0;
        foreach (var path in paths)
        {
            // The farm plan is saved even for disconnected accounts and applied on their next connect.
            var command = TelegramControlBotService.BuildFarmToggleCommand(path, enable);
            if (!backend.IsConnected(path))
                continue;
            backend.Send(command);
            accepted++;
        }
        HeadlessLog($"Auto Farm {(enable ? "start" : "stop")} sent to {accepted} connected accounts.");
    }

    private static void HeadlessLog(string message) =>
        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [Headless] {message}");

    internal static bool IsWebView2RuntimeInstalled()
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var registryView in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, registryView);
                    using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C42D7F9A0B}")
                                 ?? baseKey.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C42D7F9A0B}");
                    if (!string.IsNullOrWhiteSpace(key?.GetValue("pv")?.ToString()))
                        return true;
                }
                catch
                {
                }
            }
        }

        foreach (var directory in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                 })
        {
            if (string.IsNullOrWhiteSpace(directory))
                continue;

            foreach (var candidate in new[]
                     {
                         Path.Combine(directory, "Microsoft", "EdgeWebView", "Application"),
                         Path.Combine(directory, "Microsoft", "EdgeWebView2", "Application")
                     })
            {
                if (Directory.Exists(candidate) && Directory.EnumerateDirectories(candidate).Any())
                    return true;
            }
        }

        return false;
    }

    internal static void WriteDiagnostic(string source, string message)
    {
        var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{source}] {message}{Environment.NewLine}";

        if (!_diagnosticLoggingEnabled)
        {
            Console.Error.Write(text);
            return;
        }

        try
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(processPath))
            {
                var directory = Path.GetDirectoryName(processPath);
                if (!string.IsNullOrEmpty(directory))
                    File.AppendAllText(Path.Combine(directory, "FesticalDoomsday-diagnostics.log"), text);
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                var diagnosticDirectory = Path.Combine(localAppData, "FesticalDoomsday");
                Directory.CreateDirectory(diagnosticDirectory);
                File.AppendAllText(Path.Combine(diagnosticDirectory, "FesticalDoomsday-diagnostics.log"), text);
            }
        }
        catch
        {
        }

        Console.Error.Write(text);
    }

    private static void WriteWebViewDiagnostics()
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            var productName = Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion",
                "ProductName", "")?.ToString() ?? "";
            WriteDiagnostic("WebView2", "Windows product: " + productName);

            var runtimeInstalled = IsWebView2RuntimeInstalled();
            WriteDiagnostic("WebView2", runtimeInstalled
                ? "Runtime detected."
                : "Runtime not detected through registry and application directories.");

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                var profile = Path.Combine(localAppData, "FesticalDoomsday", "WebView2");
                Directory.CreateDirectory(profile);
                Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", profile);
                WriteDiagnostic("WebView2", "UserDataFolder: " + profile);
            }

            if (productName.Contains("Server", StringComparison.OrdinalIgnoreCase))
            {
                Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
                    "--disable-gpu --disable-gpu-compositing");
                WriteDiagnostic("WebView2", "Server mode browser arguments: --disable-gpu --disable-gpu-compositing");
            }
        }
        catch (Exception exception)
        {
            WriteDiagnostic("WebView2", "Runtime detection failed: " + exception);
        }
    }

    /// <summary>Path of crash.log: next to the executable, falling back to the base directory.</summary>
    internal static string CrashLogPath
    {
        get
        {
            var processPath = Environment.ProcessPath;
            var directory = !string.IsNullOrEmpty(processPath)
                ? Path.GetDirectoryName(processPath)
                : null;
            return Path.Combine(!string.IsNullOrEmpty(directory) ? directory : AppContext.BaseDirectory, "crash.log");
        }
    }

    internal static void WriteCrash(Exception? exception, string source)
    {
        var message = exception?.ToString() ?? "Unknown exception";
        WriteDiagnostic(source, message);

        try
        {
            File.AppendAllText(CrashLogPath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{source}]{Environment.NewLine}{message}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
