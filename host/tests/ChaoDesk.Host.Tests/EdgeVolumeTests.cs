using ChaoDesk.Host.Input;
using ChaoDesk.Host.Settings;
using Xunit;
using static ChaoDesk.Host.Desktop.NativeMethods;

namespace ChaoDesk.Host.Tests;

public class EdgeVolumeTests
{
    private static readonly RECT Primary = new() { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
    private static readonly RECT Second = new() { Left = 1920, Top = -200, Right = 5760, Bottom = 1960 };

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(540, false)]
    [InlineData(1077, false)]
    [InlineData(1078, true)]
    [InlineData(1079, true)]
    public void OnlyTheTopAndBottomRowsCount(int y, bool expected) => Assert.Equal(expected, EdgeVolume.AtEdge(y, Primary));

    [Fact]
    public void EdgesFollowTheMonitorUnderThePointer()
    {
        Assert.True(EdgeVolume.AtEdge(-200, Second));
        Assert.True(EdgeVolume.AtEdge(1959, Second));
        Assert.False(EdgeVolume.AtEdge(0, Second));
    }

    [Fact]
    public void WholeNotchesBecomeStepsAndSmallDeltasAddUp()
    {
        int pending = 0;
        Assert.Equal(1, EdgeVolume.Steps(ref pending, 120));
        Assert.Equal(-2, EdgeVolume.Steps(ref pending, -240));
        Assert.Equal(0, EdgeVolume.Steps(ref pending, 40));
        Assert.Equal(0, EdgeVolume.Steps(ref pending, 40));
        Assert.Equal(1, EdgeVolume.Steps(ref pending, 40));
        Assert.Equal(0, pending);
        Assert.Equal(0, EdgeVolume.Steps(ref pending, 60));
        Assert.Equal(0, EdgeVolume.Steps(ref pending, -60)); // a touchpad wobble cancels out
    }

    [Fact]
    public void FullscreenWindowsKeepTheirWheel()
    {
        var cover = new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        Assert.True(EdgeVolume.IsFullscreen(cover, Primary, maximised: false));
        // A maximised window can cover the screen when the taskbar hides itself: still an ordinary window.
        Assert.False(EdgeVolume.IsFullscreen(new RECT { Left = -8, Top = -8, Right = 1928, Bottom = 1088 }, Primary, maximised: true));
        Assert.False(EdgeVolume.IsFullscreen(new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 }, Primary, maximised: false));
    }

    [Fact]
    public void OnByDefault() => Assert.True(new AppSettings().EdgeWheelVolume);
}
