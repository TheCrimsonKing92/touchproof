using Mcg.AgentOrchestrator.App.OwnerConsole;

// Parallel-safe: fixed times and in-memory event snapshots.
public sealed class OwnerStatusPresenterRestartTests
{
    internal const string Goal = "b9e566f5123456781234567812345678";
    internal static readonly DateTimeOffset Opened = new(2026, 12, 8, 18, 24, 0, TimeSpan.Zero);
    internal static readonly OwnerConductEvent Scheduled = new(Opened, "loop-relaunch", Goal, "LOOP_RELAUNCH_SCHEDULED");
    internal static readonly OwnerConductEvent Sample = new(Opened.AddMinutes(1), "loop-relaunch", Goal,
        "LOOP_RELAUNCH_DRAIN active=1 liveGates=0");
    internal static readonly OwnerConductEvent Handoff = new(Opened.AddMinutes(24), "loop-stop", null,
        "LOOP_STOP reason=self-relaunch-handoff");
    internal static readonly OwnerConductEvent Ready = new(Opened.AddMinutes(25), "loop-ready", null, "LOOP_READY");

    [Fact]
    public async Task ConductEvents_ShowDrainingThenRestartingThenRunning()
    {
        var harness = new OwnerConsoleHarness();
        var builder = Builder(harness);
        var presenter = new OwnerStatusPresenter();
        var open = await builder.BuildAsync(new(Opened, Sample.Timestamp, [Scheduled, Sample], 2),
            TestContext.Current.CancellationToken);
        var status = open.Status with { ConductorRunning = ConductorLiveness.Running, ActiveGoals = 3, LiveDecisions = 2 };
        Assert.StartsWith("conductor: draining for restart (b9e566f5: 1 worker, 0 gates, 19m)", Compose(status));
        Assert.Equal("draining 19m | active: 3 | ! decisions: 2", Compose(status, width: 80));
        Assert.Equal("draining 19m", Compose(status, width: 16));
        Assert.Contains("gate: solo f99e lanes 0/20 ETA ~9m left",
            Compose(status, gate: OwnerStatusPresenterTests.PrimaryGate()));

        var restarting = builder.WithActivity(open, new(Opened, Handoff.Timestamp, [Scheduled, Sample, Handoff], 2));
        var handoff = restarting.Status with { ConductorRunning = ConductorLiveness.NotRunning, ActiveGoals = 3, LiveDecisions = 2 };
        Assert.StartsWith("conductor: restarting", Compose(handoff));
        Assert.Equal("restarting", Compose(handoff, width: 16));

        var recent = new List<OwnerConductEvent> { Scheduled, Sample, Handoff };
        OwnerConsoleStartupActivity.Append(recent, Ready);
        Assert.Contains(Ready, recent);
        var running = builder.WithActivity(restarting, new(Opened, Ready.Timestamp, recent, 2));
        Assert.StartsWith("conductor: running", Compose(running.Status with { ConductorRunning = ConductorLiveness.Running }));

        string Compose(OwnerConsoleStatus snapshot, int width = 0, OwnerConsoleGateProgress? gate = null) =>
            presenter.Compose(snapshot, gate, "off", null, Opened.AddMinutes(19), TimeZoneInfo.Utc,
                TimeSpan.FromSeconds(10), [], width);
    }

    internal static OwnerConsoleViewModelBuilder Builder(OwnerConsoleHarness harness, IOwnerQuestionSource? questions = null) =>
        new(harness.State, questions ?? harness.Questions, harness.Liveness, new Epics(), harness.Clock);

    private sealed class Epics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string id, CancellationToken token) => Task.FromResult("");
    }
}
