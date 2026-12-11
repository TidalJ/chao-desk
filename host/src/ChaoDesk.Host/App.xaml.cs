using System.Windows;
using System.Windows.Threading;
using ChaoDesk.Host.Desktop;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace ChaoDesk.Host;

public partial class App : Application
{
    static App() => StartupDiagnostics.Begin();
#if DEBUG
    public const bool IsDebugBuild = true;
#else
    public const bool IsDebugBuild = false;
#endif

    private AppHost? _host;
    private SingleInstance? _singleInstance;
    private Health.UiWatchdog? _watchdog;
    private Health.RenderHealth? _renderHealth;
    private bool _cleanedUp;

    protected override async void OnStartup(StartupEventArgs e)
    {
        StartupDiagnostics.Stage("OnStartup entered");
        base.OnStartup(e);
        if (RunHelperMode(e.Args)) return;
        bool exitRequested = e.Args.Any(a => a.Equals("--exit", StringComparison.OrdinalIgnoreCase));
        bool panelRequested = e.Args.Any(a => a.Equals("--panel", StringComparison.OrdinalIgnoreCase));

        Health.AppRestart.WaitForPrevious(e.Args); // a restart: let the old copy finish leaving first
        StartupDiagnostics.Stage("Checking single instance");
        _singleInstance = new SingleInstance(
            onShowRequested: () => Dispatcher.BeginInvoke(ShowSettings),
            onExitRequested: () => Dispatcher.BeginInvoke(ExitApp),
            onPanelRequested: () => Dispatcher.BeginInvoke(() => _host?.TogglePanel()));
        if (!_singleInstance.IsPrimary || exitRequested)
        {
            StartupDiagnostics.Record($"Early exit; primary={_singleInstance.IsPrimary}; exitRequested={exitRequested}");
            // Another instance owns the desktop: forward the request and quit.
            // A restart that finds a copy already running (both routes fired) leaves quietly instead of opening Settings.
            if (!_singleInstance.IsPrimary && !Health.AppRestart.IsRestart(e.Args))
                StartupDiagnostics.Record($"Signal running instance: {SingleInstance.SignalRunningInstance(exitRequested, panelRequested)}");
            _singleInstance.Dispose();
            _singleInstance = null;
            _cleanedUp = true;
            Shutdown();
            return;
        }

        StartupDiagnostics.Stage("Preparing data folders and normal logger");
        AppPaths.EnsureCreated();
        Logging.Initialize();
        Log.Information("Chao Desk {Version} starting (OS {Os})", typeof(App).Assembly.GetName().Version, Environment.OSVersion);
        Health.AppRestart.NoteStart(e.Args);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            Log.Fatal(ev.ExceptionObject as Exception, "Unhandled exception");
            if (ev.IsTerminating)
            {
                Health.DiagnosticDump.Write("crash");
                Health.AppRestart.TryRelaunch($"crash ({ev.ExceptionObject?.GetType().Name})");
            }
            Cleanup();
        };
        SessionEnding += (_, ev) =>
        {
            StartupDiagnostics.Record($"Windows session ending: {ev.ReasonSessionEnding}");
            Cleanup();
        };

        try
        {
            StartupDiagnostics.Stage("Constructing AppHost");
            _host = new AppHost(IsDebugBuild, ExitApp);
            StartupDiagnostics.Stage("Starting AppHost");
            await _host.StartAsync();
            if (panelRequested) _host.TogglePanel();
            StartupDiagnostics.Stage("Startup complete");
            StartHealthChecks();
            _ = Dispatcher.BeginInvoke(() => { StartupDiagnostics.Record("UI dispatcher responsive after startup"); StartupDiagnostics.Succeeded(); });
        }
        catch (Exception ex)
        {
            StartupDiagnostics.Failure($"Startup failed: {ex}");
            Log.Fatal(ex, "Failed to start");
            MessageBox.Show(Localization.Loc.F("Chao Desk could not start:\n\n{0}", ex.Message), "Chao Desk",
                MessageBoxButton.OK, MessageBoxImage.Error);
            ExitApp();
        }
    }

    private void ShowSettings() => _host?.ShowSettings();

    /// <summary>
    /// Recovery in steps, smallest first: windows that stop drawing switch to software rendering, a wallpaper whose
    /// browser process fails is rebuilt on its own (see the wallpaper manager); only a frozen window thread, drawing
    /// that software rendering cannot bring back, or a crash restarts the whole app, after writing a diagnostic dump.
    /// </summary>
    private void StartHealthChecks()
    {
        Health.AppRestart.RegisterWithWindows();
        _watchdog = new Health.UiWatchdog(Dispatcher, () =>
        {
            // Runs on the watchdog thread: the window thread cannot clean up, so end the process outright.
            Health.DiagnosticDump.Write("freeze");
            if (!Health.AppRestart.TryRelaunch("window thread frozen")) return;
            Log.CloseAndFlush();
            System.Diagnostics.Process.GetCurrentProcess().Kill(); // exit handlers could wait on the frozen thread
        });
        _renderHealth = new Health.RenderHealth(Dispatcher, () => _host?.ScreenAway == true, () =>
        {
            if (Health.AppRestart.TryRelaunch("windows stopped drawing")) ExitApp();
        });
    }

    /// <summary>
    /// The same executable doubles as the elevated helpers (file index, input) and their one-time setup.
    /// Those modes run without the single-instance check, a tray icon or any window.
    /// </summary>
    private bool RunHelperMode(string[] args)
    {
        if (args.Length == 0) return false;
        string mode = args[0].ToLowerInvariant();
        if (mode is not ("--indexer" or "--input" or "--register-task" or "--unregister-task")) return false;
        System.IO.Directory.CreateDirectory(AppPaths.Logs);
        Logging.Initialize(mode == "--input" ? "input" : "indexer");
        int code;
        try
        {
            var task = args.Length > 1 ? Desktop.HelperTask.FromKey(args[1]) : null;
            code = mode switch
            {
                "--indexer" => Files.IndexerHelper.Run(),
                "--input" => Input.InputHelper.Run(),
                "--register-task" => task != null && args.Length > 2 ? task.RegisterElevated(args[2]) : 1,
                _ => task?.UnregisterElevated() ?? 1,
            };
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "{Mode} failed", mode);
            StartupDiagnostics.Failure($"{mode} failed: {ex}");
            code = 1;
        }
        Log.CloseAndFlush();
        _cleanedUp = true;
        Shutdown(code);
        return true;
    }

    /// <summary>The wallpaper needs the WebView2 Runtime; offer the download page when it is missing.</summary>
    internal static bool CheckWebView2Runtime()
    {
        try
        {
            string version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            Log.Information("WebView2 Runtime {Version} found", version);
            return true;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Log.Error("WebView2 Runtime not installed");
            var r = MessageBox.Show(
                Localization.Loc.T("The wallpaper needs the Microsoft Edge WebView2 Runtime, which is not installed. The launcher and clipboard work without it.\n\nOpen the download page now?") +
                "\n\nhttps://developer.microsoft.com/microsoft-edge/webview2/",
                "Chao Desk", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r == MessageBoxResult.Yes)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true });
            }
            return false;
        }
    }

    private void ExitApp()
    {
        StartupDiagnostics.Record("ExitApp requested");
        Cleanup();
        Shutdown();
    }

    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        StartupDiagnostics.Stage("Cleanup started");
        Log.Information("Shutting down");
        _watchdog?.Dispose(); // shutting down may keep the window thread busy for a while
        _renderHealth?.Dispose();
        try { _host?.Dispose(); } catch (Exception ex) { Log.Warning(ex, "Host dispose failed"); }
        DesktopAttacher.RefreshDesktop();
        _singleInstance?.Dispose();
        Log.CloseAndFlush();
        StartupDiagnostics.Stage("Cleanup complete");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        StartupDiagnostics.Record($"OnExit; code={e.ApplicationExitCode}");
        Cleanup();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        StartupDiagnostics.Failure($"Dispatcher exception: {e.Exception}");
        Log.Error(e.Exception, "Unhandled UI exception");
        e.Handled = true; // keep the wallpaper alive; the error is logged
    }
}
