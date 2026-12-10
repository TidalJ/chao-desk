using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Serilog;

namespace ChaoDesk.Host.Health;

/// <summary>
/// After a burst of display changes WPF can decide that no display is attached and stop presenting: the app runs and
/// answers, but its windows stay white. The only trace is the media context's last presentation result, read here by
/// reflection. While one of our windows is on screen, each check asks it to draw and reads the result of the previous
/// request. Recovery goes in steps, smallest first: after a few missed frames the process switches to software
/// rendering (it no longer depends on the graphics driver or display state); only if frames are still missing after
/// that does the app restart.
/// </summary>
internal sealed class RenderHealth : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    public const int FailuresPerStep = 3;
    private const int NoPresent = 1; // MIL_PRESENTATION_RESULTS: the frame was rendered but not shown

    internal enum Step { Wait, SoftwareRendering, Restart }

    private static readonly MethodInfo? From;
    private static readonly FieldInfo? LastResult;

    private readonly DispatcherTimer _timer;
    private readonly Func<bool> _screenAway;
    private readonly Action _restart;
    private bool _requested, _restarting;
    private int _failures;

    /// <summary>Software rendering is in use for this session after a display fault.</summary>
    public static bool UsingSoftwareFallback { get; private set; }

    static RenderHealth()
    {
        var type = typeof(Visual).Assembly.GetType("System.Windows.Media.MediaContext");
        From = type?.GetMethod("From", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, [typeof(Dispatcher)]);
        LastResult = type?.GetField("_lastPresentationResults", BindingFlags.Instance | BindingFlags.NonPublic);
    }

    public RenderHealth(Dispatcher dispatcher, Func<bool> screenAway, Action restart)
    {
        _screenAway = screenAway;
        _restart = restart;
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

    /// <summary>One check: the failure count after it, and what to do now.</summary>
    internal static (int Failures, Step Step) Next(int failures, bool? presenting, bool softwareAlready)
    {
        if (presenting != false) return (0, Step.Wait); // drawing, or unreadable: never act on a guess
        failures++;
        if (failures < FailuresPerStep) return (failures, Step.Wait);
        return softwareAlready ? (failures, Step.Restart) : (0, Step.SoftwareRendering);
    }

    private void Check()
    {
        if (_restarting) return;
        // A locked or dark screen, or a machine going to sleep, may legitimately present nothing.
        if (_screenAway()) { _requested = false; _failures = 0; return; }
        if (_requested)
        {
            bool? presenting = IsPresenting(_timer.Dispatcher);
            var (failures, step) = Next(_failures, presenting, UsingSoftwareFallback);
            if (failures > 0 && _failures == 0) Log.Warning("Windows are not being presented; checking again");
            else if (failures == 0 && _failures > 0 && step == Step.Wait) Log.Information("Windows are presented again");
            _failures = failures;
            if (step == Step.SoftwareRendering) UseSoftwareRendering();
            else if (step == Step.Restart)
            {
                _restarting = true;
                _timer.Stop();
                Log.Error("Windows stayed undrawn with software rendering too");
                _restart();
                return;
            }
        }
        var window = Application.Current?.Windows.OfType<Window>()
            .FirstOrDefault(w => w.IsVisible && w.WindowState != WindowState.Minimized && w.ActualWidth > 0);
        _requested = window != null;
        if (window == null) { _failures = 0; return; }
        window.InvalidateVisual(); // makes WPF render (and present) a frame before the next check
    }

    /// <summary>Every open window and every one opened later draws without the graphics driver, for this session.</summary>
    private static void UseSoftwareRendering()
    {
        Log.Error("Windows stopped drawing; switching to software rendering for this session");
        UsingSoftwareFallback = true;
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        foreach (Window w in Application.Current.Windows)
        {
            if (PresentationSource.FromVisual(w) is HwndSource { CompositionTarget: HwndTarget target }) target.RenderMode = RenderMode.SoftwareOnly;
            w.InvalidateVisual();
        }
    }

    public void Dispose() => _timer.Stop();
}
