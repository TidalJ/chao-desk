using System.Windows.Threading;
using ChaoDesk.Host.Health;
using Xunit;

namespace ChaoDesk.Host.Tests;

public class HealthTests
{
    [Fact]
    public void RestartsAreLimitedPerHalfHour()
    {
        var now = new DateTime(2026, 12, 9, 22, 0, 0, DateTimeKind.Utc);
        Assert.True(AppRestart.Allowed([], now));
        Assert.True(AppRestart.Allowed([now.AddMinutes(-5), now.AddMinutes(-1)], now));
        Assert.False(AppRestart.Allowed([now.AddMinutes(-20), now.AddMinutes(-5), now.AddMinutes(-1)], now));
        Assert.True(AppRestart.Allowed([now.AddMinutes(-50), now.AddMinutes(-40), now.AddMinutes(-1)], now)); // old ones expire
    }

    [Theory]
    [InlineData(new[] { "--after", "1234" }, 1234)]
    [InlineData(new[] { "--AFTER", "77" }, 77)]
    [InlineData(new[] { "--after" }, null)]
    [InlineData(new[] { "--after", "-5" }, null)]
    [InlineData(new[] { "--panel" }, null)]
    public void ParsesTheProcessToWaitFor(string[] args, int? expected) => Assert.Equal(expected, AppRestart.ParseAfter(args));

    [Fact]
    public void OnlyRepeatedMissingFramesRecover()
    {
        Assert.Equal((1, false), RenderHealth.Next(0, false));
        Assert.Equal((2, false), RenderHealth.Next(1, false));
        Assert.Equal((3, true), RenderHealth.Next(2, false));
        Assert.Equal((0, false), RenderHealth.Next(2, true));  // one good frame clears the count
        Assert.Equal((0, false), RenderHealth.Next(2, null));  // unreadable: never restart on a guess
    }

    [Fact]
    public void TheWpfStateCanBeRead()
    {
        bool? presenting = false;
        var thread = new Thread(() => presenting = RenderHealth.IsPresenting(Dispatcher.CurrentDispatcher));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.True(presenting); // a fresh context has presented nothing yet, which is not "no present"
    }

    [Fact]
    public void WatchdogReportsThenRestarts()
    {
        Assert.Equal(UiWatchdog.Verdict.Fine, UiWatchdog.Judge(TimeSpan.FromSeconds(1)));
        Assert.Equal(UiWatchdog.Verdict.Report, UiWatchdog.Judge(TimeSpan.FromSeconds(6)));
        Assert.Equal(UiWatchdog.Verdict.Restart, UiWatchdog.Judge(TimeSpan.FromSeconds(31)));
    }
}
