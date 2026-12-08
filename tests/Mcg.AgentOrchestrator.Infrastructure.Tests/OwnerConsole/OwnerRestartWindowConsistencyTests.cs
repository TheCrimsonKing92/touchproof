using Mcg.AgentOrchestrator.App.OwnerConsole;
using static OwnerStatusPresenterRestartTests;

// Parallel-safe: fixed times and in-memory event snapshots.
public sealed class OwnerRestartWindowConsistencyTests
{
    [Theory]
    [InlineData("loop-relaunch", "LOOP_RELAUNCH_REBUILD", true)]
    [InlineData("loop-relaunch-rollback", "LOOP_RELAUNCH_ROLLBACK", true)]
    [InlineData("loop-handoff", "LOOP_HANDOFF", true)]
    [InlineData("loop-handoff", "LOOP_HANDOFF", false)]
    [InlineData("loop-handoff", "LOOP_HANDOFF_FAILED reason=publish_failed", false)]
    [InlineData("loop-handoff", "ACTIVATION_ADOPTED", false)]
    [InlineData("loop-handoff", "ACTIVATION_REVERTED reason=startup_failed", false)]
    [InlineData("loop-handoff", "ACTIVATION_FAILED_BOTH reason=startup_failed", false)]
    [InlineData("loop-stop", "LOOP_STOP reason=self-relaunch-handoff", false)]
    public async Task OneRefresh_AgreesOnLatestDrainAndRemovesItAtClose(string kind, string detail, bool goalScoped)
    {
        var harness = new OwnerConsoleHarness();
        harness.AddGoal(Goal, "Restart source", Mcg.AgentOrchestrator.Core.AgentRole.Developer);
        var builder = Builder(harness);
        var latest = Sample with { Timestamp = Opened.AddMinutes(2), Detail = "LOOP_RELAUNCH_DRAIN active=3 liveGates=2" };
        var model = await builder.BuildAsync(new(Opened, latest.Timestamp, [Scheduled, Sample, latest], 0),
            TestContext.Current.CancellationToken);
        var row = Assert.Single(model.Activity, IsDrain);
        Assert.Equal("b9e566f5", row.GoalPrefix);
        Assert.Contains("3 running workers and 2 live gates", row.Phrase);
        Assert.StartsWith("conductor: draining for restart (b9e566f5: 3 workers, 2 gates, 19m)", Status(model));

        var terminal = new OwnerConductEvent(Opened.AddMinutes(3), kind, goalScoped ? Goal : null, detail);
        var closed = builder.WithActivity(model, new(Opened, terminal.Timestamp, [Scheduled, Sample, latest, terminal], 0));
        Assert.DoesNotContain(closed.Activity, IsDrain);
        Assert.DoesNotContain("draining", Status(closed));
    }

    private static bool IsDrain(OwnerConsoleActivityItem row) =>
        row.Evidence?.Any(item => OwnerEventFields.Head(item) == "LOOP_RELAUNCH_DRAIN") == true;

    private static string Status(OwnerConsoleViewModel model) => new OwnerStatusPresenter().Compose(
        model.Status, null, "off", null, Opened.AddMinutes(19), TimeZoneInfo.Utc, TimeSpan.FromSeconds(10), []);
}
