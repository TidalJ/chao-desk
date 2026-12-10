using System.IO;
using Microsoft.Diagnostics.NETCore.Client;
using Serilog;

namespace ChaoDesk.Host.Health;

/// <summary>
/// Before recovering from a freeze or a crash, a small dump of this process (every thread's stack, no heap; about
/// 40 MB) goes to the logs folder, so the cause can be found afterwards instead of hidden by the restart. The
/// runtime's diagnostics server writes it. The newest few are kept; they never leave this computer.
/// Evidence must never stand in the way of recovery: the dump has a time limit (it can wait forever on a thread the
/// runtime cannot reach), and while one is still stuck no other is started.
/// </summary>
internal static class DiagnosticDump
{
    public const int Kept = 3;
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(15);
    public static string Folder => Path.Combine(AppPaths.Logs, "dumps");

    private static Task? _pending;
    private static readonly object Gate = new();

    /// <summary><paramref name="kind"/> goes into the file name ("freeze", "crash").</summary>
    public static string? Write(string kind) => WriteTo(Folder, kind, TimeLimit);

    internal static string? WriteTo(string folder, string kind, TimeSpan limit)
    {
        Task<string?> work;
        lock (Gate)
        {
            if (_pending is { IsCompleted: false })
            {
                Log.Warning("Skipped a diagnostic dump: an earlier one has not finished");
                return null;
            }
            string path = Path.Combine(folder, $"chaodesk-{kind}-{DateTime.Now:yyyyMMdd-HHmmss}.dmp");
            work = Task.Factory.StartNew(() => WriteNow(folder, path), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _pending = work;
        }
        if (work.Wait(limit)) return work.Result;
        Log.Warning("A diagnostic dump did not finish within {Seconds} s; going on without it", limit.TotalSeconds);
        return null;
    }

    private static string? WriteNow(string folder, string path)
    {
        try
        {
            Directory.CreateDirectory(folder);
            new DiagnosticsClient(Environment.ProcessId).WriteDump(DumpType.Normal, path, logDumpGeneration: false);
            Prune(folder);
            Log.Warning("Diagnostic dump written: {Path}", path);
            return path;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not write a diagnostic dump");
            return null;
        }
    }

    private static void Prune(string folder)
    {
        foreach (var old in new DirectoryInfo(folder).GetFiles("chaodesk-*.dmp").OrderByDescending(f => f.LastWriteTimeUtc).Skip(Kept))
        {
            try { old.Delete(); } catch (IOException) { /* in use: next time */ }
        }
    }
}
