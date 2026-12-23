using System.Data;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Terminal.Gui.App;

public sealed class OwnerRefreshCoordinatorUnchangedRenderTests
{
    [Fact]
    public async Task Refresh_IdenticalContentUpdatesFreshnessWithoutPostingAnotherRender()
    {
        var clock = new OwnerConsoleTestClock();
        var harness = new OwnerConsoleHarness(clock);
        harness.AddGoal("11111111", "Example goal", AgentRole.Developer);
        var snapshot = harness.Kernel.ExportSnapshot();
        harness.Kernel.ReplaceWithSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal with { Timeline = [] }).ToArray()
        });
        harness.Questions.Items.Add(new("question", "11111111", OwnerQuestionKind.HumanInput, "Choose a default?"));
        var activity = new OwnerConductEvent(clock.Now, "acceptance", "11111111", "result=failed reason=example");
        DateTimeOffset? tick = null;
        var snapshots = new OwnerConsoleRefreshGoalSnapshots(harness.State);
        var builder = new OwnerConsoleViewModelBuilder(harness.State, harness.Questions, harness.Liveness,
            new Epics(), clock, snapshots: snapshots, gateProgress: _ => OwnerConsoleGateProgress.Idle(),
            latestTick: () => tick);
        var notifier = new Notifier();
        var controller = OwnerConsoleControllerFactory.Create(harness.Questions, harness.Answers, new Dialogs(),
            harness.State, harness.Tail, harness.Conductor, harness.DigestReport, harness.Digest, clock,
            notifier: notifier);
        using var app = Application.Create();
        using var view = new OwnerConsoleFullScreenView(app, controller, () => Task.CompletedTask, clock: clock);
        var landedToday = 0;
        var invokes = 0;
        var posts = new List<string>();
        using var refresh = new OwnerRefreshCoordinator(clock, TestContext.Current.CancellationToken,
            builder, null, snapshots, new(clock), new(), null, (_, _) => [activity], () => landedToday, _ => { },
            action => { invokes++; action(); }, (phase, action) => { posts.Add(phase); action(); }, () => view);

        await refresh.RefreshAsync(skipIfBusy: true);

        Assert.Equal("refresh-render", Assert.Single(posts));
        Assert.Equal(2, invokes);
        Assert.DoesNotContain("refreshed", view.StatusText);
        Assert.Contains("landed today: 0", view.StatusText);
        var board = BoardLines();
        var decisions = view.DecisionLines.ToArray();
        var activityLines = view.ActivityLines.ToArray();
        Assert.NotEmpty(board);
        Assert.NotEmpty(decisions);
        Assert.NotEmpty(activityLines);
        const string failure = "refresh failed: test failure";
        view.ShowNotice(failure, OwnerConsoleNoticeSeverity.Failure, OwnerConsoleNoticeSource.Refresh);
        Assert.Equal(failure, Assert.Single(view.NoticeStrip.Visible).Text);
        Assert.Contains(failure, view.NoticeText);
        clock.Now = clock.Now.AddSeconds(4);

        await refresh.RefreshAsync(skipIfBusy: true);

        Assert.Equal("refresh-render", Assert.Single(posts));
        Assert.Equal(5, invokes);
        Assert.DoesNotContain("refreshed", view.StatusText);
        Assert.Empty(view.NoticeStrip.Visible);
        Assert.DoesNotContain(failure, view.NoticeText);
        Assert.Equal(board, BoardLines());
        Assert.Equal(decisions, view.DecisionLines.ToArray());
        Assert.Equal(activityLines, view.ActivityLines.ToArray());

        landedToday = 1;
        await refresh.RefreshAsync(skipIfBusy: true);

        Assert.Equal(new[] { "refresh-render", "refresh-render" }, posts);
        Assert.Equal(7, invokes);
        Assert.Contains("landed today: 1", view.StatusText);

        // With a known running tick, repeating the same model can trigger a stale-tick bell.
        tick = clock.Now;
        await refresh.RefreshAsync(skipIfBusy: true);
        Assert.Equal(3, posts.Count);
        Assert.Equal(0, notifier.Alarms);
        var rendered = Assert.IsType<OwnerConsoleViewModel>(controller.Model);
        var selectedDecisionId = controller.SelectedDecisionId;
        Assert.NotNull(selectedDecisionId);
        var modelApplications = 0;
        controller.ModelApplied += () => modelApplications++;

        clock.Now = clock.Now.AddMinutes(16);
        await refresh.RefreshAsync(skipIfBusy: true);

        Assert.Equal(3, posts.Count);
        Assert.Equal(12, invokes);
        Assert.Equal(1, notifier.Alarms);
        Assert.Same(rendered, controller.Model);
        Assert.Equal(selectedDecisionId, controller.SelectedDecisionId);

        clock.Now = clock.Now.AddSeconds(4);
        await refresh.RefreshAsync(skipIfBusy: true);

        Assert.Equal(3, posts.Count);
        Assert.Equal(15, invokes);
        Assert.Equal(1, notifier.Alarms);
        Assert.Same(rendered, controller.Model);
        Assert.Equal(selectedDecisionId, controller.SelectedDecisionId);
        Assert.Equal(0, modelApplications);
        Assert.DoesNotContain("refreshed", view.StatusText);
        Assert.DoesNotContain("stale", view.StatusText);
        Assert.Equal(board, BoardLines());
        Assert.Equal(decisions, view.DecisionLines.ToArray());
        Assert.Equal(activityLines, view.ActivityLines.ToArray());

        string[] BoardLines() => view.BoardTable.Rows.Cast<DataRow>()
            .Select(row => string.Join("|", row.ItemArray)).ToArray();
    }

    private sealed class Epics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string id, CancellationToken token) => Task.FromResult(string.Empty);
    }

    private sealed class Notifier : IOwnerConsoleNotifier
    {
        internal int Alarms { get; private set; }

        public void Notify(OwnerConsoleNotificationTier tier)
        {
            if (tier == OwnerConsoleNotificationTier.Alarm) Alarms++;
        }
    }

    private sealed class Dialogs : IOwnerConsoleDialogs
    {
        public Task<bool> ConfirmAsync(string title, string text) => throw new InvalidOperationException("Unexpected dialog.");
        public Task<string?> PromptTextAsync(string title, string text) => throw new InvalidOperationException("Unexpected dialog.");
        public Task ShowTextAsync(string title, string text) => throw new InvalidOperationException("Unexpected dialog.");
    }
}
