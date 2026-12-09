using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Serilog;

namespace ChaoDesk.Host.Health;

/// <summary>
/// After a burst of display changes WPF can decide that no display is attached and stop presenting for good: the app
/// runs and answers, but every one of its windows is white until it restarts. The only trace is the media context's
/// last presentation result, read here by reflection. While one of our windows is on screen, each check asks it to
/// draw and reads the result of the previous request; several "nothing presented" in a row restart the app.
/// </summary>
internal sealed class RenderHealth : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    public const int FailuresBeforeRestart = 3;
    private const int NoPresent = 1; // MIL_PRESENTATION_RESULTS: the frame was rendered but not shown

    private static readonly MethodInfo? From;
    private static readonly FieldInfo? LastResult;

    private readonly DispatcherTimer _timer;
    private readonly Func<bool> _screenAway;
    private readonly Action _recover;
    private bool _requested, _recovering;
    private int _failures;

    static RenderHealth()
    {
        var type = typeof(System.Windows.Media.Visual).Assembly.GetType("System.Windows.Media.MediaContext");
        From = type?.GetMethod("From", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, [typeof(Dispatcher)]);
        LastResult = type?.GetField("_lastPresentationResults", BindingFlags.Instance | BindingFlags.NonPublic);
    }

    public RenderHealth(Dispatcher dispatcher, Func<bool> screenAway, Action recover)
    {
        _screenAway = screenAway;
        _recover = recover;
        if (From == null || LastResult == null) Log.Warning("Render health check unavailable in this WPF version");
        _timer = new DispatcherTimer(Interval, DispatcherPriority.Background, (_, _) => Check(), dispatcher);
    }

    /// <summary>False when the last frame was not presented; null when the state cannot be read.</summary>
    internal static bool? IsPresenting(Dispatcher dispatcher)
    {
        if (From == null || LastResult == null) return null;
        try
        {
            object? context = From.Invoke(null, [dispatcher]);
            return context == null ? null : Convert.ToInt32(LastResult.GetValue(context)) != NoPresent;
        }
        catch (Exception) { return null; }
    }

    /// <summary>One check: the failure count after it, and whether to recover now.</summary>
    internal static (int Failures, bool Recover) Next(int failures, bool? presenting) =>
        presenting == false ? (failures + 1, failures + 1 >= FailuresBeforeRestart) : (0, false);

    private void Check()
    {
        if (_recovering) return;
        // A locked or dark screen, or a machine going to sleep, may legitimately present nothing.
        if (_screenAway()) { _requested = false; _failures = 0; return; }
        if (_requested)
        {
            bool? presenting = IsPresenting(_timer.Dispatcher);
            (int failures, bool recover) = Next(_failures, presenting);
            if (failures > 0 && _failures == 0) Log.Warning("Windows are not being presented; checking again");
            else if (failures == 0 && _failures > 0) Log.Information("Windows are presented again");
            _failures = failures;
            if (recover)
            {
                _recovering = true;
                _timer.Stop();
                Log.Error("Windows stayed undrawn for {Checks} checks", failures);
                _recover();
                return;
            }
        }
        var window = Application.Current?.Windows.OfType<Window>()
            .FirstOrDefault(w => w.IsVisible && w.WindowState != WindowState.Minimized && w.ActualWidth > 0);
        _requested = window != null;
        if (window == null) { _failures = 0; return; }
        window.InvalidateVisual(); // makes WPF render (and present) a frame before the next check
    }

    public void Dispose() => _timer.Stop();
}
