using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Terminal.Gui.Text;

// Parallel-safe: presenters, controllers and dialog captures are test-owned, and time inputs are fixed.
public sealed class OwnerStatusPresenterTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 5, 0, TimeSpan.Zero);
    private static readonly OwnerConsoleStatus Status = new(ConductorLiveness.NotRunning, 3, 2, 0, TimeSpan.FromSeconds(42), 5);
    private readonly OwnerStatusPresenter _presenter = new();

    [Fact]
    public void HealthyHeader_ContainsOnlyGlanceableStatus()
    {
        var status = Status with { ConductorRunning = ConductorLiveness.Running, HiddenQuestions = 2 };
        var header = _presenter.Compose(status, null, "on", Now, Now, TimeZoneInfo.Utc, TimeSpan.FromSeconds(10), []);

        Assert.Equal("conductor: running | active: 3 | ! decisions: 2 | landed today: 5", header);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(-1, "")]
    [InlineData(0, "")]
    [InlineData(1, " | stale 1m")]
    public void BecomesStaleOnlyAfterThreeRefreshIntervals(int? ticksPastBoundary, string freshnessSuffix)
    {
        var header = Compose(refreshedAt: ticksPastBoundary.HasValue ? Now : null,
            now: Now.AddSeconds(30).AddTicks(ticksPastBoundary.GetValueOrDefault()));

        Assert.Equal("conductor: stopped | active: 3 | ! decisions: 2 | landed today: 5" + freshnessSuffix, header);
    }

    [Fact]
    public async Task HelpDialog_ShowsCurrentStatusAlongsideKeyHelp()
    {
        var harness = new OwnerConsoleHarness();
        var dialogs = new OwnerConsoleActivityOutcomeTests.DialogCapture();
        using var controller = OwnerConsoleControllerFactory.Create(harness.Questions, harness.Answers, dialogs,
            harness.State, harness.Tail, harness.Conductor, harness.DigestReport, harness.Digest, new OwnerConsoleTestClock());
        var keyHelp = OwnerConsoleKeyHints.HelpText;

        await controller.ShowHelpAsync();
        Assert.Equal(("Help", $"{keyHelp}\n\nhidden: 0\nbell: on"), Assert.Single(dialogs.Messages));

        controller.Apply(new(Status with { HiddenQuestions = 214 }, [], [], []));
        await controller.RunCommandAsync("bell off");
        await controller.ShowHelpAsync();
        Assert.Equal(("Help", $"{keyHelp}\n\nhidden: 214\nbell: off"), dialogs.Messages[^1]);

        await controller.RunCommandAsync("bell on");
        await controller.RunCommandAsync("bell attention off");
        await controller.ShowHelpAsync();
        Assert.Equal(("Help", $"{keyHelp}\n\nhidden: 214\nbell: calm on, attention off, alarm on, decision on"), dialogs.Messages[^1]);
    }

    [Fact]
    public void AppendsFailedToday()
    {
        Assert.Equal("conductor: stopped | active: 3 | ! decisions: 2 | landed today: 5 | failed today: 1",
            Compose(Status with { FailedToday = 1 }));
    }

    [Fact]
    public void AppendsWorkingLabelsInSuppliedOrder()
    {
        Assert.Equal("conductor: stopped | active: 3 | ! decisions: 2 | landed today: 5 | working: refresh after conductor event, command",
            Compose(working: ["refresh after conductor event", "command"]));
    }

    [Fact]
    public void PreservesGateAndSuffixOrder()
    {
        Assert.Equal("conductor: stopped | gate: idle 2m | active: 3 | ! decisions: 2 | landed today: 5 | stale 6m | failed today: 1 | working: refresh, command",
            _presenter.Compose(Status with { FailedToday = 1 },
                OwnerConsoleGateProgress.Idle(TimeSpan.FromMinutes(2)), "on", Now, Now.AddMinutes(6),
                TimeZoneInfo.Utc, TimeSpan.FromSeconds(10), ["refresh", "command"]));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("disagrees")]
    [InlineData("missing-plan")]
    [InlineData("different-selection")]
    public async Task Compose_PrimaryGateMember_HeaderAndRowShareCountAndEstimate(string memberView)
    {
        var gate = PrimaryGate(memberView);
        var (header, model, _) = await RenderBoardAsync(gate);
        var row = Assert.Single(model.Board).Stage;

        Assert.Contains("gate: solo f99e lanes 0/20 ETA ~9m left", header);
        Assert.Equal("in gate: lanes 0/20, ETA ~9m left", row);
    }

    [Theory]
    [InlineData(40, "solo")]
    [InlineData(56, "cohort")]
    [InlineData(55, "concurrent")]
    public void Compose_ClippedGateSummary_KeepsFailingMarker(int width, string scenario)
    {
        var primary = PrimaryGate();
        var failedLane = primary.Lanes[0] with { State = OwnerConsoleGateLaneState.Done, Outcome = "failed" };
        var failing = primary with { Lanes = [failedLane, .. primary.Lanes.Skip(1)] };
        var gate = scenario switch
        {
            "cohort" => failing with { Kind = "cohort", Members = [.. failing.Members, new("11111111", "Second")] },
            "concurrent" => primary with { ConcurrentRuns = [primary, failing with { ExecutionId = "second-run" }] },
            _ => failing
        };
        var status = Status with { ConductorRunning = ConductorLiveness.Running };

        var line = _presenter.Compose(status, gate, "off", null, Now, TimeZoneInfo.Utc, TimeSpan.FromSeconds(10), [], width);

        Assert.StartsWith("running|gate: ", line);
        Assert.EndsWith("… FAILING", line);
        Assert.True(line.GetColumns() <= width, line);
    }

    [Theory]
    [InlineData("known")]
    [InlineData("full")]
    [InlineData("partial")]
    [InlineData("overrun")]
    [InlineData("members")]
    [InlineData("concurrent")]
    [InlineData("failing")]
    public async Task Render_LiveGates_LabelEveryLaneRatio(string scenario)
    {
        var primary = PrimaryGate();
        var gate = scenario switch
        {
            "full" => primary with { Selection = new(true, "ExampleReason") },
            "partial" => primary with { Selection = new(false, null) },
            "overrun" => primary with { OverrunSeconds = 120 },
            "members" => primary with { Kind = "cohort",
                Members = [.. primary.Members, new("11111111", "Second"), new("22222222", "Third"),
                    new("33333333", "Fourth"), new("44444444", "Fifth")] },
            "concurrent" => primary with { ConcurrentRuns = [primary, primary with { ExecutionId = "second-run" }] },
            "failing" => primary with { Lanes = [primary.Lanes[0] with
                { State = OwnerConsoleGateLaneState.Done, Outcome = "failed" }, .. primary.Lanes.Skip(1)] },
            _ => primary
        };
        var (header, model, goal) = await RenderBoardAsync(gate);
        var detail = DetailGateLine(new OwnerGoalDetailSnapshot(goal, null, []).WithGate(model.Gate));
        var compactHeader = OwnerConsoleGateFormatter.StatusSegment(gate, compact: true);
        var surfaces = model.Board.Select(row => row.Stage).Prepend(detail).Prepend(compactHeader).Prepend(header);

        foreach (var text in surfaces)
        {
            Assert.Matches(@"\blanes \d+/\d+\b", text);
            Assert.DoesNotMatch(@"(?<!\blanes )\b\d+/\d+\b", text);
        }
    }

    [Fact]
    public async Task Render_CanonicalScheduleUnknown_AllSurfacesUseTheSamePhrase()
    {
        var gate = PrimaryGate("disagrees") with { LanePlanAvailable = false, EtaAvailable = false };
        var (header, model, goal) = await RenderBoardAsync(gate);
        var row = Assert.Single(model.Board).Stage;
        var detail = DetailGateLine(new OwnerGoalDetailSnapshot(goal, null, []).WithGate(model.Gate));

        Assert.Contains("gate: solo f99e schedule unknown ETA unknown elapsed 18m", header);
        Assert.Equal("in gate: schedule unknown, ETA unknown", row);
        Assert.Contains("Gate: solo, 1 member, schedule unknown, ETA unknown", detail);
        Assert.All(new[] { header, row, detail }, text => Assert.DoesNotMatch(@"\b\d+/\d+\b", text));
    }

    [Fact]
    public async Task Render_FixedBoardWithLiveGate_KeepsVisibleLineCount()
    {
        // HEAD 33c12dbca: one status line, one board row, one additional detail line.
        const int preChangeGateLines = 3;
        var (header, model, goal) = await RenderBoardAsync(PrimaryGate(), width: 100);
        var row = Assert.Single(model.Board);
        var detail = new OwnerGoalDetailSnapshot(goal, null, []).WithGate(model.Gate);
        var detailLines = RenderDetail(detail).Split(Environment.NewLine);
        var detailWithoutGate = RenderDetail(detail with { Gate = null }).Split(Environment.NewLine);

        Assert.Contains("lanes 0/20 ETA ~9m left", header);
        Assert.Contains("lanes 0/20, ETA ~9m left", row.Stage);
        Assert.Single(detailLines, line => line.StartsWith("Gate:", StringComparison.Ordinal));
        Assert.Equal(1, detailLines.Length - detailWithoutGate.Length);
        Assert.Equal(preChangeGateLines, header.Split('\n').Length + model.Board.Length +
            detailLines.Length - detailWithoutGate.Length);
    }

    internal static OwnerConsoleGateProgress PrimaryGate(string memberView = "same")
    {
        const string id = "f99e01e9123456781234567812345678";
        var elapsed = TimeSpan.FromMinutes(18);
        var lanes = Enumerable.Range(0, 20).Select(index => new OwnerConsoleGateLane(
            $"Lane {index}", OwnerConsoleGateLaneState.Planned, "", "", TimeSpan.Zero, null, false,
            IsScheduled: true)).ToArray();
        var primary = new OwnerConsoleGateProgress(true, "solo", [new(id, "Goal")], Now - elapsed,
            elapsed, lanes, 0, 540, 0, 20, LanePlanAvailable: true, EtaAvailable: true, ExecutionId: "primary-run");
        if (memberView == "same") return primary;
        var member = memberView == "missing-plan"
            ? primary with { Lanes = [], LanePlanAvailable = false, EtaAvailable = false }
            : primary with { Lanes = lanes.Select((lane, index) => index < 5 ? lane with
                { State = OwnerConsoleGateLaneState.Done, Outcome = "passed" } : lane).ToArray(), RemainingSeconds = 120 };
        if (memberView == "different-selection")
            member = member with { Selection = new(true, "Member execution reason") };
        return primary with { MemberViews = new Dictionary<string, OwnerConsoleGateProgress>
            { [id] = member with { ExecutionId = "member-run" } } };
    }

    private static async Task<(string Header, OwnerConsoleViewModel Model, Goal Goal)> RenderBoardAsync(
        OwnerConsoleGateProgress gate, int width = 0)
    {
        var harness = new OwnerConsoleHarness();
        harness.AddGoal(gate.Members[0].Id, "Gate member", AgentRole.Developer);
        var snapshot = harness.Kernel.ExportSnapshot();
        harness.Kernel.ReplaceWithSnapshot(snapshot with { Goals = snapshot.Goals.Select(goal => goal with
        {
            Status = GoalStatus.Verifying,
            Timeline = [new(goal.Id, null, ProgressKind.GoalPolicyDecision, "entered Verifying", Now)]
        }).ToArray() });
        var builder = new OwnerConsoleViewModelBuilder(harness.State, harness.Questions, harness.Liveness,
            new Epics(), harness.Clock, gateProgress: _ => gate);
        var model = await builder.BuildBoardAsync(TestContext.Current.CancellationToken);
        Assert.Same(gate, model.Gate);
        var header = new OwnerStatusPresenter().Compose(model.Status, model.Gate, "off", null, Now,
            TimeZoneInfo.Utc, TimeSpan.FromSeconds(10), [], width);
        return (header, model, harness.Kernel.Goals.Single());
    }

    private static string DetailGateLine(OwnerGoalDetailSnapshot detail) =>
        Assert.Single(RenderDetail(detail).Split(Environment.NewLine),
            line => line.StartsWith("Gate:", StringComparison.Ordinal));

    private static string RenderDetail(OwnerGoalDetailSnapshot detail)
    {
        var output = new OwnerConsoleHarness.FakeOutput();
        OwnerConsoleGoalDetailFormatter.Render(detail, output, TimeZoneInfo.Utc);
        return output.Text;
    }

    private sealed class Epics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string id, CancellationToken token) => Task.FromResult("");
    }

    private string Compose(OwnerConsoleStatus? status = null, DateTimeOffset? refreshedAt = null,
        DateTimeOffset? now = null, IReadOnlyCollection<string>? working = null) =>
        _presenter.Compose(status ?? Status, null, "off", refreshedAt, now ?? Now,
            TimeZoneInfo.Utc, TimeSpan.FromSeconds(10), working ?? []);
}
