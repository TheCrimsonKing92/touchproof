using System.Text.Json;
using System.Text.RegularExpressions;
using Terminal.Gui.Input;
using Mcg.AgentOrchestrator.App.OwnerConsole;

// Parallel-safe: each test owns its coordinator, headless view and fake clock.
public sealed class OwnerConsoleGateProgressPaneRouteTests
{
    [Fact]
    public async Task Refresh_ProgressBatches_ReadOnlyPanesUntilGoalChanges()
    {
        using var fixture = new OwnerConsoleRefreshReuseFixture(marker: false);
        var refresh = fixture.Coordinator();
        await refresh.RefreshAsync();
        Assert.Equal(1, fixture.State.Boards);
        Assert.Equal(1, fixture.Source.Reads);
        Assert.Equal(1, Calls(fixture, "activity"));
        Assert.Equal(1, Calls(fixture, "decisions"));
        Assert.Equal(1, fixture.GateReads);

        OwnerConductEvent Item(string kind, string detail = "") =>
            new(fixture.Clock.Now, kind, "11111111", detail);
        OwnerConductEvent[][] batches =
        [
            [Item("gate-progress", "lane=a"), Item("gate-progress", "lane=b"), Item("gate-progress", "lane=c")],
            [Item("remote-lane")],
            [Item("gate-progress"), Item("remote-lane"), Item("tick-completed")]
        ];
        var expectedGateReads = 1;
        foreach (var batch in batches)
        {
            await refresh.RefreshAsync(batch, scope: OwnerConsoleRefreshScope.None);
            Assert.Equal(1, fixture.State.Boards);
            Assert.Equal(1, fixture.Source.Reads);
            Assert.Equal(1, Calls(fixture, "board"));
            Assert.Equal(1, Calls(fixture, "activity"));
            Assert.Equal(1, Calls(fixture, "decisions"));
            Assert.Equal(++expectedGateReads, fixture.GateReads);
        }

        await refresh.RefreshAsync([Item("gate-progress"),
            Item("goal", "GOAL goal=11111111 state=Verified result=held reason=waiting")],
            scope: OwnerConsoleRefreshScope.None);
        Assert.Equal(2, fixture.State.Boards);
        Assert.Equal(2, fixture.Source.Reads);
        Assert.Equal(2, Calls(fixture, "activity"));
        Assert.Equal(2, Calls(fixture, "decisions"));
        Assert.Equal(++expectedGateReads, fixture.GateReads);

        // Periodic refreshes have no event batch and must still run all loaders.
        await refresh.RefreshAsync(skipIfBusy: true);
        Assert.Equal(3, fixture.State.Boards);
        Assert.Equal(3, Calls(fixture, "activity"));
        Assert.Equal(3, Calls(fixture, "decisions"));
    }

    [Theory]
    [InlineData("GATE-PROGRESS")]
    [InlineData("REMOTE-LANE")]
    [InlineData("EVIDENCE_START")]
    [InlineData("EVIDENCE_END")]
    [InlineData("goal")]
    [InlineData("landed")]
    public void IsPaneOnly_OtherKinds_KeepFullRoute(string kind) =>
        Assert.False(OwnerConsoleEventRoute.IsPaneOnly(new(DateTimeOffset.UnixEpoch, kind, "goal", "")));

    [Fact]
    public async Task TickOnlyRepaintsStatusAndGate()
    {
        using var f = new OwnerConsoleRefreshReuseFixture { ViewTrace = new() };
        var refresh = f.Coordinator();
        await refresh.RefreshAsync();
        await Tick();
        var before = f.Controller!.Model!;
        f.ViewTrace.Mark("before-refresh");
        Assert.Equal(f.Clock.Now, before.Status.LatestTickAt);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        await Tick();

        AssertPartial(f);
        Assert.Equal(before.Status with { LatestTickAt = f.Clock.Now }, f.Controller.Model!.Status);
        Assert.Equal(before.Board, f.Controller.Model.Board);

        Task Tick() => refresh.RefreshAsync([new(f.Clock.Now, "tick-completed", "11111111", "")],
            scope: OwnerConsoleRefreshScope.None);
    }

    [Fact]
    public async Task GateOnlyRepaintsOpenDialogAndStatus()
    {
        using var f = new OwnerConsoleRefreshReuseFixture { ViewTrace = new() };
        var gate = new OwnerConsoleGateProgress(true, "solo", [new("11111111", "")], f.Clock.Now,
            TimeSpan.Zero, [], 0, 0, 0, 1);
        f.Builder = new(f.State, f.Source, f.Harness.Liveness, new Epics(), f.Clock,
            latestTick: () => f.Clock.Now, gateProgress: _ => gate);
        var refresh = f.Coordinator();
        await refresh.RefreshAsync();
        await Progress();
        await f.View.HandleKeyAsync(new Key('g'));
        Assert.True(f.View.GateView.IsOpen);
        Assert.Contains("solo", f.View.StatusText);
        Assert.Contains("GATE solo | elapsed 0m", f.View.GateView.Lines);
        var before = f.Controller!.Model!;
        f.ViewTrace.Mark("before-refresh");
        gate = gate with { Kind = "train", Elapsed = TimeSpan.FromMinutes(2) };
        await Progress();

        AssertPartial(f);
        Assert.Equal(before.Status, f.Controller.Model!.Status);
        Assert.Same(gate, f.Controller.Model.Gate);
        Assert.Contains("train", f.View.StatusText);
        Assert.True(f.View.GateView.IsOpen);
        Assert.Contains("GATE train | elapsed 2m", f.View.GateView.Lines);

        Task Progress() => refresh.RefreshAsync([new(f.Clock.Now, "gate-progress", "11111111", "")],
            scope: OwnerConsoleRefreshScope.None);
    }

    [Fact]
    public async Task IdenticalPaneRefreshKeepsAppliedModel()
    {
        using var f = new OwnerConsoleRefreshReuseFixture { ViewTrace = new() };
        var refresh = f.Coordinator();
        await refresh.RefreshAsync();
        OwnerConductEvent[] batch = [new(f.Clock.Now, "gate-progress", "11111111", "")];
        await refresh.RefreshAsync(batch, scope: OwnerConsoleRefreshScope.None);
        var before = f.Controller!.Model!;
        f.View.ShowNotice("refresh failed", OwnerConsoleNoticeSeverity.Failure, OwnerConsoleNoticeSource.Refresh);
        Assert.Contains("refresh failed", f.View.NoticeText);
        f.ViewTrace.Mark("before-refresh");
        await refresh.RefreshAsync(batch, scope: OwnerConsoleRefreshScope.None);
        Assert.DoesNotContain("refresh failed", f.View.NoticeText);
        Assert.Same(before, f.Controller.Model);
        Assert.Equal(new RenderCounts(0, 0, 0, 0, 0), Counts(f));
    }

    [Theory]
    [InlineData("board")]
    [InlineData("decision")]
    [InlineData("activity")]
    public async Task ContentChangeRebuildsAllPanes(string change)
    {
        using var f = new OwnerConsoleRefreshReuseFixture(marker: false) { ViewTrace = new() };
        var refresh = f.Coordinator();
        await refresh.RefreshAsync();
        f.ViewTrace.Mark("before-refresh");
        switch (change)
        {
            case "board":
                f.State.Visible.Remove("22222222");
                await refresh.RefreshAsync();
                Assert.Single(f.Controller!.Model!.Board);
                break;
            case "decision":
                f.Source.Items.Add(new("question", "11111111", OwnerQuestionKind.HumanInput, "Choose a branch?"));
                await refresh.RefreshAsync();
                Assert.Equal("question", Assert.Single(f.Controller!.Model!.Decisions).Id);
                break;
            case "activity":
                await refresh.RefreshAsync([new(f.Clock.Now, "loop-start", null, "LOOP_START")]);
                Assert.Equal("loop-start", Assert.Single(f.Controller!.Model!.Activity).Kind);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        var after = Counts(f);
        Assert.True(after.Full > 0);
        Assert.True(after.Board > 0);
        Assert.True(after.Decisions > 0);
        Assert.True(after.Activity > 0);
    }

    [Fact]
    public void EachOtherSurfaceIndependentlyRequiresFullRender()
    {
        var model = new OwnerConsoleViewModel(new(ConductorLiveness.Running, 0, 0, 0, null, 0), [], [], []);
        var next = model with { Status = model.Status with { LandedToday = 1 } };
        Assert.Equal(OwnerConsoleRepaint.StatusAndGate, OwnerConsolePaneRenderer.Classify(model, next));
        Full(next with { Board = [new("1111", "", "Title", "Active", "running", null, "11111111")] });
        Full(next with { Decisions = [new("id", 1, "11111111", "1111", OwnerQuestionKind.HumanInput,
            "Choose", "Choose a branch?", null, null, null)] });
        Full(next with { Escalations = [new("1111", "Needs attention")] });
        Full(next with { Activity = [new(DateTimeOffset.UnixEpoch, "goal", "goal", "1111", "updated")] });
        Full(next with { DecisionsState = new(Loading: true) });
        Full(next with { ActivityState = new(Loading: true) });
        Full(next with { BoardScope = new("All projects", 2, null) });

        void Full(OwnerConsoleViewModel changed) =>
            Assert.Equal(OwnerConsoleRepaint.Full, OwnerConsolePaneRenderer.Classify(model, changed));
    }

    private sealed record RenderCounts(int Full, int Partial, int Board, int Decisions, int Activity);

    private static RenderCounts Counts(OwnerConsoleRefreshReuseFixture fixture)
    {
        using var stream = new MemoryStream();
        fixture.ViewTrace!.Export(stream);
        using var receipt = JsonDocument.Parse(stream.ToArray());
        var records = receipt.RootElement.GetProperty("Records").Deserialize<OwnerConsoleInputTraceRecord[]>()!;
        var start = Array.FindIndex(records, record => record.Phase == "before-refresh");
        Assert.True(start > 0);
        var initial = records.Take(start).Select(record => record.Phase).ToHashSet();
        Assert.Contains("render", initial);
        Assert.Contains("board-source-replacement", initial);
        Assert.Contains("decisions-source-replacement", initial);
        Assert.Contains("activity-source-replacement", initial);
        int Count(string phase) => records.Skip(start).Count(record => record.Phase == phase && record.Boundary == "begin");
        return new(Count("render"), Count("status-gate-render"), Count("board-source-replacement"),
            Count("decisions-source-replacement"), Count("activity-source-replacement"));
    }

    private static void AssertPartial(OwnerConsoleRefreshReuseFixture fixture) =>
        Assert.Equal(new RenderCounts(0, 1, 0, 0, 0), Counts(fixture));

    private sealed class Epics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string id, CancellationToken token) => Task.FromResult("");
        public Task<IReadOnlyDictionary<string, string>> GetTitlesAsync(IReadOnlyCollection<string> ids, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
    }

    private static int Calls(OwnerConsoleRefreshReuseFixture fixture, string loader)
    {
        var detail = fixture.Timings.Detail();
        var match = Regex.Match(detail, @"\b" + loader + @"=(\d+)/");
        Assert.True(match.Success, $"No {loader} count in {detail}");
        return int.Parse(match.Groups[1].Value);
    }
}
