using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Terminal.Gui.App;
using Terminal.Gui.Input;

// Parallel-safe: each test owns its kernel, clock, view and dialog capture.
public sealed class OwnerConsoleActivityOutcomeTests
{
    [Fact]
    public async Task ThreeLandingsAreOneOutcomeAndSuccessfulRestartIsSilent()
    {
        using var scene = new Scene();
        scene.AddGoals();
        var time = scene.Harness.Clock.GetUtcNow();
        OwnerConductEvent[] events =
        [
            new(time, "loop-relaunch", "11111111", "LOOP_RELAUNCH_SCHEDULED"),
            new(time, "loop-relaunch", "22222222", "LOOP_RELAUNCH_SCHEDULED"),
            new(time, "loop-relaunch", "33333333", "LOOP_RELAUNCH_SCHEDULED"),
            new(time.AddSeconds(1), "loop-handoff", null, "ACTIVATION_ADOPTED reason=none")
        ];
        await scene.Render(events);
        Assert.Equal($"{time.ToLocalTime():HH:mm:ss} Landed together: Search (11111111), Export (22222222), Help (33333333)",
            Assert.Single(scene.View.ActivityLines));
    }

    [Fact]
    public async Task JointFailureAndRetryAreOneOutcomeNamingBothGoals()
    {
        using var scene = new Scene();
        scene.AddGoals();
        var time = scene.Harness.Clock.GetUtcNow();
        await scene.Render([
            new(time, "acceptance-cohort", null, "ACCEPTANCE_COHORT_CHILD_COMPLETED members=11111111-full-goal+22222222-full-goal reason=child-result-published verdict=failed"),
            new(time.AddSeconds(1), "acceptance-cohort", null, "ACCEPTANCE_COHORT tick=4 members=11111111,22222222 outcome=failed attribution=Indeterminate partitions=11111111:Passed,22222222:Passed"),
            new(time.AddSeconds(2), "acceptance-cohort", "11111111", "ACCEPTANCE_COHORT tick=4 result=held"),
            new(time.AddSeconds(2), "acceptance-cohort", "22222222", "ACCEPTANCE_COHORT tick=4 result=held")]);
        Assert.Equal($"{time.AddSeconds(1).ToLocalTime():HH:mm:ss} Joint test run for Search, Export: failed (an unrelated flaky test failed); retrying automatically",
            Assert.Single(scene.View.ActivityLines));
    }

    [Fact]
    public async Task QuestionsAndHoldsShowTheirResolutionInChronologicalOrder()
    {
        using var scene = new Scene();
        scene.AddGoals();
        var time = scene.Harness.Clock.GetUtcNow();
        scene.Harness.Questions.Items.Add(new("q1", "11111111", OwnerQuestionKind.HumanInput, "Keep this direction?"));
        await scene.Render([]);
        scene.Harness.Questions.Items.Clear();
        await scene.Render([
            new(time, "goal-escalation", "11111111", "steward-owner-question question=Keep this direction?"),
            new(time.AddSeconds(1), "goal-lifecycle", "11111111", "HumanInputReceived"),
            new(time.AddSeconds(2), "goal-stalled", "11111111", "GOAL_STALLED owner=none repeatedForSeconds=300 blocker=waiting_for_approval"),
            new(time.AddSeconds(2), "goal-escalation", "11111111", "ownerless-hold-stalled heldForSeconds=300 blocker=waiting_for_approval"),
            new(time.AddSeconds(3), "train-receipt-released", "11111111", "result=released")]);
        Assert.Equal(new[] { "Needs you: 11111111 Keep this direction?", "Resolved: 11111111 Search: Keep this direction?",
            "Waiting: Search has been held 5 min: waiting for your approval", "Moving again: Search" },
            scene.Controller.Model!.Activity.Reverse().Select(item => item.Phrase));
    }

    [Fact]
    public async Task RealSingleGoalFailureShowsTheCheckAndDeveloperReturn()
    {
        using var scene = new Scene();
        scene.AddGoals();
        var time = scene.Harness.Clock.GetUtcNow();
        await scene.Render([
            new(time, "acceptance", "11111111", "ACCEPTANCE goal=11111111 result=failed checks=Build_main"),
            new(time.AddSeconds(1), "goal-lifecycle", "11111111", "TaskDispatched role=Developer")]);
        scene.View.ActivityModel.ToggleView(scene.Controller.Model, 200);
        Assert.Contains($"{time.ToLocalTime():HH:mm:ss} 11111111 Search: failed its tests (the check Build main failed); sent back to the Developer",
            scene.View.ActivityLines);
        Assert.Contains($"{time.AddSeconds(1).ToLocalTime():HH:mm:ss} 11111111 Developer started on Search", scene.View.ActivityLines);
    }

    [Theory]
    [InlineData("acceptance", "ACCEPTANCE result=passed", "passed its tests")]
    [InlineData("goal-lifecycle", "TaskFailed role=Reviewer outcome=finding", "a problem needs correction")]
    [InlineData("goal-stalled", "GOAL_STALLED repeatedForSeconds=300 blocker=waiting_for_approval", "waiting for your approval")]
    [InlineData("acceptance-cohort", "ACCEPTANCE_COHORT members=11111111,22222222 outcome=failed attribution=FirstMemberFailed", ": failed (its own checks failed)")]
    public async Task LongTitlesKeepTheOutcomeVisibleInTheActivityPane(string kind, string detail, string outcome)
    {
        using var scene = new Scene();
        scene.Harness.AddGoal("11111111", "Search " + new string('x', 150), AgentRole.Developer);
        scene.Harness.AddGoal("22222222", "Export " + new string('y', 150), AgentRole.Developer);
        await scene.Render([new(scene.Harness.Clock.GetUtcNow(), kind, "11111111", detail)]);
        scene.View.Fit(118, 40);
        var line = Assert.Single(scene.View.ActivityLines);
        Assert.Contains(outcome, line[..Math.Min(118, line.Length)]);
        Assert.Contains("…", line);
    }

    [Fact]
    public async Task EnterExplainsTheSelectedPaneLineWithFourParts()
    {
        using var scene = new Scene();
        scene.AddGoals();
        await scene.Render([new(scene.Harness.Clock.GetUtcNow(), "acceptance", "11111111", "result=passed")]);
        await scene.View.HandleKeyAsync(Key.Tab);
        await scene.View.HandleKeyAsync(Key.Tab);
        await scene.View.HandleKeyAsync(Key.Enter);
        var dialog = Assert.Single(scene.Dialogs.Messages);
        Assert.Equal("What this means", dialog.Title);
        var parts = dialog.Text.Split('\n').TakeWhile(line => line != "Diagnostics").Where(line => line.Length > 0).ToArray();
        Assert.Equal(4, parts.Length);
        Assert.Equal("What happened: " + Assert.Single(scene.View.ActivityLines), parts[0]);
        Assert.StartsWith("Reason: ", parts[1]);
        Assert.StartsWith("Next step: ", parts[2]);
        Assert.StartsWith("Owner action: ", parts[3]);
        Assert.Contains("No.", parts[3]);
        Assert.Contains("Goal ID: 11111111", dialog.Text);
        const string noQuestion = "No owner question is listed in DECISIONS for this event";
        Assert.Equal(1, dialog.Text.Split(noQuestion, StringSplitOptions.None).Length - 1);
        Assert.Contains(noQuestion, parts[3]);
        Assert.DoesNotContain(noQuestion, parts[2]);
    }

    [Fact]
    public async Task MeaningStillNamesTheMatchingDecisionsRow()
    {
        using var scene = new Scene();
        scene.AddGoals();
        scene.Harness.Questions.Items.Add(new("q1", "11111111", OwnerQuestionKind.HumanInput, "Continue?"));
        await scene.Render([]);
        var model = scene.Controller.Model!;
        var item = Assert.Single(model.Activity);
        var decision = Assert.Single(model.Decisions);
        var text = OwnerActivityExplanation.Explain(item, model.Decisions);
        Assert.Contains($"Owner action: Yes. Open DECISIONS row [{decision.Number}] 11111111 HumanInput: Continue?", text);
        Assert.Contains("Next step: still waiting on you. Work waits for your answer.", text);
        Assert.Contains("Reason: Continue?", text);
    }

    [Fact]
    public void ResolvedMeaningNamesGoalOnceAndRetainsResolutionAndNextStep()
    {
        var time = DateTimeOffset.UnixEpoch;
        var item = new OwnerConsoleActivityItem(time, "goal-escalation", "outcome", "11111111", "raw",
            "Search", "11111111 escalated: needs a rebase", "needs a rebase", "Work can continue.",
            Resolution: new(time.AddSeconds(5), Actor: "author"));
        var text = OwnerActivityExplanation.Explain(item);
        Assert.Equal(1, text.Split("11111111", StringSplitOptions.None).Length - 1);
        Assert.Contains("Reason: needs a rebase", text);
        Assert.Contains($"Next step: resolved at {time.AddSeconds(5).ToLocalTime():HH:mm:ss} by the Author. Work can continue.", text);
        Assert.Contains($"Owner action: No. Resolved at {time.AddSeconds(5).ToLocalTime():HH:mm:ss} by the Author.", text);
    }

    [Fact]
    public async Task EnterWithNoticeExplainsFirstMiddleLastHistoryRows()
    {
        using var scene = new Scene();
        scene.AddGoals();
        var time = scene.Harness.Clock.GetUtcNow();
        await scene.Render([
            new(time, "acceptance", "11111111", "result=passed"),
            new(time.AddSeconds(1), "acceptance", "22222222", "result=passed"),
            new(time.AddSeconds(2), "acceptance", "33333333", "result=passed")]);
        Assert.Equal(3, scene.View.ActivityLines.Count);
        scene.View.ShowNotice("questions unavailable", OwnerConsoleNoticeSeverity.Failure, OwnerConsoleNoticeSource.Refresh);
        await scene.View.HandleKeyAsync(Key.Tab);
        await scene.View.HandleKeyAsync(Key.Tab);
        foreach (var row in new[] { 0, scene.View.ActivityLines.Count / 2, scene.View.ActivityLines.Count - 1 })
        {
            scene.View.ActivityPane.SelectedItem = row;
            var before = scene.Dialogs.Messages.Count;
            await scene.View.HandleKeyAsync(Key.Enter);
            Assert.Equal(before + 1, scene.Dialogs.Messages.Count);
            var dialog = scene.Dialogs.Messages[^1];
            Assert.Equal("What this means", dialog.Title);
            Assert.StartsWith("What happened: " + scene.View.ActivityLines[row] + "\n", dialog.Text);
            Assert.Contains("questions unavailable", scene.View.NoticeText);
        }
        var opened = scene.Dialogs.Messages.Count;
        scene.View.Render(scene.Controller.Model! with { ActivityState = new(Error: "log unavailable") });
        await scene.View.HandleKeyAsync(Key.CursorDown);
        await scene.View.HandleKeyAsync(Key.Enter);
        Assert.Equal(opened, scene.Dialogs.Messages.Count);
    }

    [Fact]
    public async Task DisappearingQuestionAndClearedHoldAreObservedWithoutNewConductorVocabulary()
    {
        using var scene = new Scene();
        scene.AddGoals();
        var question = new OwnerQuestion("q1", "11111111", OwnerQuestionKind.HumanInput, "Continue?");
        scene.Harness.Questions.Items.Add(question);
        var snapshot = scene.Harness.Kernel.ExportSnapshot();
        scene.Harness.Kernel.ReplaceWithSnapshot(snapshot with { Goals = snapshot.Goals.Select(goal => goal with
            { CurrentHold = new GoalHoldSnapshot("h1", "owner-review-hold", "waiting_for_approval", scene.Harness.Clock.GetUtcNow()) }).ToArray() });
        OwnerConductEvent[] events = [
            new(scene.Harness.Clock.GetUtcNow().AddMinutes(-5), "goal-escalation", "11111111", "steward-owner-question question=Continue?"),
            new(scene.Harness.Clock.GetUtcNow().AddMinutes(-4), "goal-stalled", "11111111", "GOAL_STALLED repeatedForSeconds=60 blocker=waiting_for_approval")];
        await scene.Render(events);
        scene.Harness.Questions.Items.Clear();
        scene.Harness.Kernel.ReplaceWithSnapshot(snapshot);
        await scene.Render(events);
        Assert.Contains(scene.Controller.Model!.Activity, item => item.Phrase == "Resolved: 11111111 Search: Continue?");
        Assert.Contains(scene.Controller.Model.Activity, item => item.Phrase == "Moving again: Search");
    }

    internal sealed class Scene : IDisposable
    {
        internal readonly OwnerConsoleHarness Harness;
        internal readonly DialogCapture Dialogs = new();
        internal readonly IApplication App = Terminal.Gui.App.Application.Create();
        internal readonly OwnerConsoleViewModelBuilder Builder;
        internal readonly OwnerConsoleScreenController Controller;
        internal readonly OwnerConsoleFullScreenView View;
        internal Scene(IGoalEventTail? tail = null, Func<OwnerConductEvent, OwnerActivityTestEvidence?>? evidence = null,
            Func<OwnerConsoleHarness, IOwnerQuestionSource>? questions = null, OwnerConsoleInputDiagnostics? diagnostics = null,
            OwnerConsoleTestClock? clock = null)
        {
            Harness = new(clock ?? new OwnerConsoleTestClock());
            var source = questions?.Invoke(Harness) ?? Harness.Questions;
            Builder = new(Harness.State, source, Harness.Liveness, new Epics(), Harness.Clock, evidence);
            Controller = OwnerConsoleControllerFactory.Create(source, Harness.Answers, Dialogs, Harness.State, tail ?? Harness.Tail,
                Harness.Conductor, Harness.DigestReport, Harness.Digest, Harness.Clock);
            View = OwnerConsoleActivitySceneView.Create(App, Controller, Harness.Clock, diagnostics);
        }
        internal void AddGoals()
        {
            Harness.AddGoal("11111111", "Search", AgentRole.Developer);
            Harness.AddGoal("22222222", "Export", AgentRole.Developer);
            Harness.AddGoal("33333333", "Help", AgentRole.Developer);
        }
        internal async Task Render(IReadOnlyList<OwnerConductEvent> events) =>
            View.Render(await Builder.BuildAsync(new(Harness.Clock.GetUtcNow(), null, events, 0)));
        public void Dispose() { View.Dispose(); App.Dispose(); }
    }
    internal sealed class DialogCapture : IOwnerConsoleDialogs
    {
        internal readonly List<(string Title, string Text)> Messages = [];
        public Task ShowTextAsync(string title, string text) { Messages.Add((title, text)); return Task.CompletedTask; }
        public Task<bool> ConfirmAsync(string title, string text) => throw new InvalidOperationException();
        public Task<string?> PromptTextAsync(string title, string text) => throw new InvalidOperationException();
    }
    private sealed class Epics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string id, CancellationToken token) => Task.FromResult("");
    }
}
