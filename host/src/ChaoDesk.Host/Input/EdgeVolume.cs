using static ChaoDesk.Host.Desktop.NativeMethods;

namespace ChaoDesk.Host.Input;

/// <summary>
/// The mouse wheel turned with the pointer on the top or bottom edge of a screen changes the system volume.
/// Pure rules only; the mouse hook applies them.
/// </summary>
internal static class EdgeVolume
{
    /// <summary>How close to the edge counts, in physical pixels (a pointer pushed against the edge sits on the last row).</summary>
    public const int Band = 2;

    /// <summary>One wheel notch.</summary>
    public const int Notch = 120;

    public static bool AtEdge(int y, RECT monitor) => y < monitor.Top + Band || y >= monitor.Bottom - Band;

    /// <summary>
    /// Adds a wheel delta and returns the whole notches it completes (positive: louder). Precision wheels and
    /// touchpads send smaller deltas; the rest waits in <paramref name="pending"/> for the next event.
    /// </summary>
    public static int Steps(ref int pending, int delta)
    {
        pending += delta;
        int steps = pending / Notch;
        pending -= steps * Notch;
        return steps;
    }

    /// <summary>
    /// A fullscreen game or video (a window covering the whole screen that is not just maximised) keeps its own
    /// wheel: games use it at the edges too.
    /// </summary>
    public static bool IsFullscreen(RECT window, RECT monitor, bool maximised) =>
        !maximised && window.Left <= monitor.Left && window.Top <= monitor.Top &&
        window.Right >= monitor.Right && window.Bottom >= monitor.Bottom;
}
