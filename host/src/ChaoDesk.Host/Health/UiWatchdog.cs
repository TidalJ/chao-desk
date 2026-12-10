using System.Diagnostics;
using System.Windows.Threading;
using Serilog;

namespace ChaoDesk.Host.Health;

/// <summary>
/// Hotkeys, the tray and every window run on the one window thread; if it stops answering, the whole app looks dead.
/// A background thread pings it every second: a long silence is logged with a diagnostic dump of what it is stuck
/// on, and a silence past <see cref="RestartAfter"/> restarts the app. Gaps in this thread's own timing (sleep,
/// resume) start the count over.
/// </summary>
internal sealed class UiWatchdog : IDisposable
{
    public static readonly TimeSpan ReportAfter = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RestartAfter = TimeSpan.FromSeconds(30);

    internal enum Verdict { Fine, Report, Restart }

    private readonly Dispatcher _ui;
    private readonly Action _restart;
    private readonly Thread _thread;
    private readonly RecoveryBudget _stallDumps = new(1, TimeSpan.FromMinutes(30));
    private volatile bool _stopped;
    private long _answered = Environment.TickCount64;

    public UiWatchdog(Dispatcher ui, Action restart)
    {
        _ui = ui;
        _restart = restart;
        _thread = new Thread(Run) { IsBackground = true, Name = "ChaoDesk.UiWatchdog", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    internal static Verdict Judge(TimeSpan silent) =>
        silent >= RestartAfter ? Verdict.Restart : silent >= ReportAfter ? Verdict.Report : Verdict.Fine;

    private void Run()
    {
        long lastLoop = Environment.TickCount64;
        bool reported = false;
        while (!_stopped)
        {
            Thread.Sleep(1000);
            long now = Environment.TickCount64;
            if (now - lastLoop > 5000) Volatile.Write(ref _answered, now); // this thread was not running: sleep or resume
            lastLoop = now;
            try { _ui.BeginInvoke(DispatcherPriority.Send, () => Volatile.Write(ref _answered, Environment.TickCount64)); }
            catch (Exception) { return; } // the dispatcher is shutting down
            var silent = TimeSpan.FromMilliseconds(now - Volatile.Read(ref _answered));
            switch (Judge(silent))
            {
                case Verdict.Fine when reported:
                    reported = false;
                    Log.Information("Window thread answers again");
                    break;
                case Verdict.Report when !reported:
                    reported = true;
                    Log.Warning("Window thread has not answered for {Seconds:0} s", silent.TotalSeconds);
                    // What it is stuck on, even when it recovers by itself (at most one such dump per half hour). On
                    // another thread: this loop must keep counting, or the wait would look like sleep and reset it.
                    if (_stallDumps.TryTake(DateTime.UtcNow)) _ = Task.Run(() => DiagnosticDump.Write("stall"));
                    break;
                case Verdict.Restart when !Debugger.IsAttached:
                    Log.Error("Window thread frozen for {Seconds:0} s", silent.TotalSeconds);
                    _stopped = true;
                    _restart();
                    return;
            }
        }
    }

    public void Dispose() => _stopped = true;
}
