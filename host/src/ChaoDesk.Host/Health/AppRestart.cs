using System.Diagnostics;
using System.Globalization;
using System.IO;
using Serilog;

namespace ChaoDesk.Host.Health;

/// <summary>
/// Brings the app back by itself after a crash, a frozen window thread or windows that stopped drawing: a fresh copy
/// starts with <c>--after &lt;pid&gt;</c> and waits for this process to end before taking over. At most a few
/// restarts per half hour, so a fault that strikes again right after start cannot loop.
/// </summary>
internal static class AppRestart
{
    public const string AfterArg = "--after";
    public const int MaxRestarts = 3;
    public static readonly TimeSpan Span = TimeSpan.FromMinutes(30);

    private static readonly object Gate = new();
    private static bool _started;
    private static string HistoryFile => Path.Combine(AppPaths.DataRoot, "restarts.txt");

    /// <summary>Starts the replacement; the caller then ends this process. False when not allowed or it failed.</summary>
    public static bool TryRelaunch(string reason)
    {
        lock (Gate)
        {
            if (_started) return true;
            try
            {
                var now = DateTime.UtcNow;
                var recent = ReadHistory().Where(t => now - t < Span).ToList();
                if (!Allowed(recent, now))
                {
                    Log.Error("Not restarting after {Reason}: {Count} restarts in the last {Minutes} minutes", reason, recent.Count, Span.TotalMinutes);
                    return false;
                }
                recent.Add(now);
                Directory.CreateDirectory(AppPaths.DataRoot);
                File.WriteAllLines(HistoryFile, recent.Select(t => t.ToString("O", CultureInfo.InvariantCulture)));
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

    private static IEnumerable<DateTime> ReadHistory()
    {
        if (!File.Exists(HistoryFile)) return [];
        return File.ReadAllLines(HistoryFile)
            .Select(l => DateTime.TryParse(l, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : (DateTime?)null)
            .Where(t => t != null).Select(t => t!.Value).ToList();
    }
}
