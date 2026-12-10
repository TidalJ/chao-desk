using System.IO;
using System.Windows.Threading;
using ChaoDesk.Host.Health;
using Xunit;
using Step = ChaoDesk.Host.Health.RenderHealth.Step;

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
    public void BothRestartRoutesAreRecognised()
    {
        Assert.True(AppRestart.IsRestart(["--after", "12"]));
        Assert.True(AppRestart.IsRestart(["--restarted"]));
        Assert.False(AppRestart.IsRestart([]));
        Assert.False(AppRestart.IsRestart(["--panel"]));
    }

    [Fact]
    public void DrawingRecoversInStepsSmallestFirst()
    {
        Assert.Equal((1, Step.Wait), RenderHealth.Next(0, false, softwareAlready: false));
        Assert.Equal((2, Step.Wait), RenderHealth.Next(1, false, softwareAlready: false));
        Assert.Equal((0, Step.SoftwareRendering), RenderHealth.Next(2, false, softwareAlready: false)); // first: no driver
        Assert.Equal((1, Step.Wait), RenderHealth.Next(0, false, softwareAlready: true));
        Assert.Equal((3, Step.Restart), RenderHealth.Next(2, false, softwareAlready: true));            // last: restart
        Assert.Equal((0, Step.Wait), RenderHealth.Next(2, true, softwareAlready: false));  // one good frame clears the count
        Assert.Equal((0, Step.Wait), RenderHealth.Next(2, null, softwareAlready: true));   // unreadable: never act on a guess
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

    [Fact]
    public void RecoveryBudgetRefillsOverTime()
    {
        var budget = new RecoveryBudget(2, TimeSpan.FromMinutes(10));
        var t = new DateTime(2026, 12, 9, 22, 0, 0, DateTimeKind.Utc);
        Assert.True(budget.TryTake(t));
        Assert.True(budget.TryTake(t.AddMinutes(1)));
        Assert.False(budget.TryTake(t.AddMinutes(2)));  // spent: the caller moves to its next step
        Assert.True(budget.TryTake(t.AddMinutes(10)));  // the first one expired
        Assert.False(budget.TryTake(t.AddMinutes(10.5)));
    }

    [Fact]
    public void DumpsShowWhereThreadsAreAndOnlyTheNewestStay()
    {
        string folder = Path.Combine(Path.GetTempPath(), "chaodesk-dump-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            for (int i = 0; i < DiagnosticDump.Kept; i++)
                File.WriteAllText(Path.Combine(folder, $"chaodesk-old{i}-2026.dmp"), "");
            string? path = DiagnosticDump.WriteTo(folder, "test", TimeSpan.FromMinutes(1));
            Assert.NotNull(path);
            Assert.True(new FileInfo(path!).Length > 1_000_000);
            Assert.Equal(DiagnosticDump.Kept, Directory.GetFiles(folder, "*.dmp").Length);
            Assert.Contains(path!, Directory.GetFiles(folder, "*.dmp"));
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }
}
