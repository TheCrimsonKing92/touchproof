using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Terminal.Gui.Text;

// Parallel-safe: the presenter is stateless and all time inputs are fixed values.
public sealed class OwnerStatusPresenterTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 5, 0, TimeSpan.Zero);
    private static readonly OwnerConsoleStatus Status = new(ConductorLiveness.NotRunning, 3, 2, 0, TimeSpan.FromSeconds(42), 5);
    private readonly OwnerStatusPresenter _presenter = new();

    [Theory]
    [InlineData(false, "conductor: stopped | active: 3 | decisions: 2 | last event: 42s | landed today: 5 | bell: off")]
    [InlineData(true, "conductor: running | active: 3 | decisions: 2 | last event: 42s | landed today: 5 | bell: off")]
    public void FormatsConductorState(bool running, string expected)
    {
        Assert.Equal(expected, Compose(Status with { ConductorRunning = running ? ConductorLiveness.Running : ConductorLiveness.NotRunning }));
    }

    [Fact]
    public void AppendsHiddenQuestions()
    {
        Assert.Equal("conductor: stopped | active: 3 | decisions: 2 | last event: 42s | landed today: 5 | bell: off | hidden: 2",
            Compose(Status with { HiddenQuestions = 2 }));
    }

    [Theory]
    [InlineData(-1, "conductor: stopped | active: 3 | decisions: 2 | last event: 42s | landed today: 5 | bell: off | refreshed 00:05:00")]
    [InlineData(0, "conductor: stopped | active: 3 | decisions: 2 | last event: 42s | landed today: 5 | bell: off | refreshed 00:05:00")]
    [InlineData(1, "conductor: stopped | active: 3 | decisions: 2 | last event: 42s | landed today: 5 | bell: off | stale 1m")]
    public void BecomesStaleOnlyAfterThreeRefreshIntervals(int ticksPastBoundary, string expected)
    {
        Assert.Equal(expected, Compose(refreshedAt: Now, now: Now.AddSeconds(30).AddTicks(ticksPastBoundary)));
    }

    [Fact]
    public void ConvertsRefreshTimeToSuppliedLocalZone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test+02", TimeSpan.FromHours(2), "Test+02", "Test+02");

        Assert.Equal("conductor: stopped | active: 3 | decisions: 2 | last event: 42s | landed today: 5 | bell: off | refreshed 02:05:00",
            Compose(refreshedAt: Now, localZone: zone));
    }

    [Fact]
    public void AppendsFailedToday()
    {
        Assert.Equal("conductor: stopped | active: 3 | decisions: 2 | last event: 42s | landed today: 5 | bell: off | failed today: 1",
            Compose(Status with { FailedToday = 1 }));
    }

    [Fact]
    public void AppendsWorkingLabelsInSuppliedOrder()
    {
        Assert.Equal("conductor: stopped | active: 3 | decisions: 2 | last event: 42s | landed today: 5 | bell: off | working: refresh after conductor event, command",
            Compose(working: ["refresh after conductor event", "command"]));
    }

    [Fact]
    public void PreservesGateAndSuffixOrder()
    {
        Assert.Equal("conductor: stopped | gate: idle 2m | active: 3 | decisions: 2 | last event: 42s | landed today: 5 | bell: on | hidden: 2 | stale 6m | failed today: 1 | working: refresh, command",
            _presenter.Compose(Status with { HiddenQuestions = 2, FailedToday = 1 },
                OwnerConsoleGateProgress.Idle(TimeSpan.FromMinutes(2)), "on", Now, Now.AddMinutes(6),
                TimeZoneInfo.Utc, TimeSpan.FromSeconds(10), ["refresh", "command"]));
    }

    [Theory]
    [InlineData(null, "conductor: stopped | active: 3 | decisions: 2 | last event: unknown | landed today: 5 | bell: off")]
    [InlineData(59.6, "conductor: stopped | active: 3 | decisions: 2 | last event: 60s | landed today: 5 | bell: off")]
    [InlineData(60.0, "conductor: stopped | active: 3 | decisions: 2 | last event: 1m | landed today: 5 | bell: off")]
    [InlineData(3600.0, "conductor: stopped | active: 3 | decisions: 2 | last event: 1h | landed today: 5 | bell: off")]
    public void PreservesEventAgeFormatting(double? seconds, string expected)
    {
        var status = Status with { LastEventAge = seconds is { } value ? TimeSpan.FromSeconds(value) : null };

        Assert.Equal(expected, Compose(status));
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
        DateTimeOffset? now = null, TimeZoneInfo? localZone = null, IReadOnlyCollection<string>? working = null) =>
        _presenter.Compose(status ?? Status, null, "off", refreshedAt, now ?? Now,
            localZone ?? TimeZoneInfo.Utc, TimeSpan.FromSeconds(10), working ?? []);
}
