using System.Diagnostics;
using System.Globalization;
using System.IO;
using Serilog;
using static ChaoDesk.Host.Desktop.NativeMethods;

namespace ChaoDesk.Host.Health;

/// <summary>
/// The last step of recovery: the whole app starts again. Two routes, like other Windows desktop apps:
/// <list type="bullet">
/// <item>Windows Error Reporting (Application Recovery and Restart) restarts it with <c>--restarted</c> after any
/// crash, native ones included, or after the user closes it as "not responding" (only once it has run a minute).</item>
/// <item>When the app itself sees a managed crash, a frozen window thread or windows that cannot draw, it starts a
/// fresh copy with <c>--after &lt;pid&gt;</c> that waits for this process to end. Windows' restart is withdrawn
/// first, so there is only ever one.</item>
/// </list>
/// Either way at most a few restarts per half hour; past that the app stays down rather than loop.
/// </summary>
internal static class AppRestart
{
    public const string AfterArg = "--after", RestartedArg = "--restarted";
    public const int MaxRestarts = 3;
    public static readonly TimeSpan Span = TimeSpan.FromMinutes(30);

    private static readonly object Gate = new();
    private static bool _started;
    private static string HistoryFile => Path.Combine(AppPaths.DataRoot, "restarts.txt");

    /// <summary>Asks Windows to restart the app after a crash or hang, while restarts are still allowed.</summary>
    public static void RegisterWithWindows()
    {
        lock (Gate)
        {
            if (_started || !Allowed(ReadHistory(), DateTime.UtcNow)) return;
            int hr = RegisterApplicationRestart(RestartedArg, RESTART_NO_PATCH | RESTART_NO_REBOOT);
            if (hr != 0) Log.Warning("Could not register for restart by Windows: 0x{Result:X8}", hr);
        }
    }

    /// <summary>A start after a restart counts toward the limit, whichever route brought it.</summary>
    public static void NoteStart(string[] args)
    {
        if (!IsRestart(args)) return;
        Log.Warning("Started again after a {Route} restart", args.Contains(RestartedArg, StringComparer.OrdinalIgnoreCase) ? "Windows" : "self");
        if (args.Contains(RestartedArg, StringComparer.OrdinalIgnoreCase)) Record(DateTime.UtcNow); // ours were recorded when started
    }

    public static bool IsRestart(string[] args) =>
        args.Any(a => a.Equals(AfterArg, StringComparison.OrdinalIgnoreCase) || a.Equals(RestartedArg, StringComparison.OrdinalIgnoreCase));

    /// <summary>Starts the replacement; the caller then ends this process. False when not allowed or it failed.</summary>
    public static bool TryRelaunch(string reason)
    {
        lock (Gate)
        {
            if (_started) return true;
            UnregisterApplicationRestart(); // ours or none: never both
            try
            {
                var now = DateTime.UtcNow;
                var recent = ReadHistory().Where(t => now - t < Span).ToList();
                if (!Allowed(recent, now))
                {
                    Log.Error("Not restarting after {Reason}: {Count} restarts in the last {Minutes} minutes", reason, recent.Count, Span.TotalMinutes);
                    return false;
                }
                Record(now);
                Log.Warning("Restarting Chao Desk: {Reason}", reason);
                StartupDiagnostics.Failure($"Restarting: {reason}");
                Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{AfterArg} {Environment.ProcessId}") { UseShellExecute = false });
                _started = true;
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not restart after {Reason}", reason);
                return false;
            }
        }
    }

    internal static bool Allowed(IEnumerable<DateTime> history, DateTime now) => history.Count(t => now - t < Span) < MaxRestarts;

    /// <summary>A replacement waits (briefly) for the process it replaces, so the single-instance check sees it gone.</summary>
    public static void WaitForPrevious(string[] args)
    {
        if (ParseAfter(args) is not { } pid) return;
        try
        {
            using var previous = Process.GetProcessById(pid);
            if (!previous.WaitForExit(20_000)) StartupDiagnostics.Record($"Process {pid} still running after 20 s");
        }
        catch (ArgumentException) { /* already gone */ }
        catch (Exception ex) { StartupDiagnostics.Record($"Waiting for process {pid} failed: {ex.Message}"); }
    }

    internal static int? ParseAfter(string[] args)
    {
        int i = Array.FindIndex(args, a => a.Equals(AfterArg, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) && pid > 0
            ? pid : null;
    }

    private static void Record(DateTime now)
    {
        try
        {
            var recent = ReadHistory().Where(t => now - t < Span).Append(now);
            Directory.CreateDirectory(AppPaths.DataRoot);
            File.WriteAllLines(HistoryFile, recent.Select(t => t.ToString("O", CultureInfo.InvariantCulture)));
        }
        catch (Exception ex) { Log.Warning(ex, "Could not record the restart"); }
    }

    private static List<DateTime> ReadHistory()
    {
        try
        {
            if (!File.Exists(HistoryFile)) return [];
            return File.ReadAllLines(HistoryFile)
                .Select(l => DateTime.TryParse(l, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : (DateTime?)null)
                .Where(t => t != null).Select(t => t!.Value).ToList();
        }
        catch (IOException) { return []; }
    }
}
