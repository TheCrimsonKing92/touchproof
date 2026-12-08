using Mcg.AgentOrchestrator.App.OwnerConsole;
using Terminal.Gui.App;
using static OwnerStatusPresenterRestartTests;

// Parallel-safe: owns its clock, harness and uninitialized application.
public sealed class OwnerConsoleRestartDrainNoticeTests
{
    [Fact]
    public async Task Render_RefreshesOneDrainNoticeAndClearsItAtHandoff()
    {
        var clock = new OwnerConsoleTestClock
        {
            Now = Opened.AddMinutes(19),
            Zone = TimeZoneInfo.CreateCustomTimeZone("Drain test", TimeSpan.FromHours(2), "Drain test", "Drain test")
        };
        var harness = new OwnerConsoleHarness(clock);
        var builder = Builder(harness);
        var token = TestContext.Current.CancellationToken;
        using IApplication app = Application.Create();
        using var controller = OwnerConsoleControllerFactory.Create(harness.Questions, harness.Answers,
            new TerminalGuiOwnerConsoleDialogs(app, token), harness.State, harness.Tail, harness.Conductor,
            harness.DigestReport, harness.Digest, clock);
        using var view = new OwnerConsoleFullScreenView(app, controller, () => Task.CompletedTask, clock: clock);
        view.NoticeStrip.SetProgramHealth("Program health advisory");

        var model = await builder.BuildAsync(new(Opened, Sample.Timestamp, [Scheduled, Sample], 0), token);
        view.Render(model);
        var notice = Assert.Single(view.NoticeStrip.Visible, item => item.Source == OwnerConsoleNoticeSource.RestartDrain);
        const string expected = "Restart drain since 20:24: no new dispatch, Author or Steward rounds until the conductor restarts.";
        Assert.Equal(expected, notice.Text);
        Assert.Contains("Restart drain since 20:24", view.NoticeText);
        clock.Now = clock.Now.AddSeconds(1);
        view.Render(await builder.BuildAsync(new(Opened, Sample.Timestamp, [Scheduled, Sample], 0), token));
        Assert.Equal(notice, Assert.Single(view.NoticeStrip.Visible, item => item.Source == OwnerConsoleNoticeSource.RestartDrain));

        view.Render(builder.WithActivity(model, new(Opened, Handoff.Timestamp, [Scheduled, Sample, Handoff], 0)));
        Assert.Equal(OwnerConsoleNoticeSource.ProgramHealth, Assert.Single(view.NoticeStrip.Visible).Source);
        Assert.DoesNotContain("Restart drain since", view.NoticeText);
    }
}
