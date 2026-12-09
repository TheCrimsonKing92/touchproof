using System.Text.Json;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Terminal.Gui.App;
using AgentRole = Mcg.AgentOrchestrator.Core.AgentRole;
using static OwnerStatusPresenterRestartTests;

public sealed class OwnerConsoleStartupActivityTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InitialHeadlessViewShowsOnlyClassifiedHistoryNewestFirst()
    {
        var path = Path.Combine(Path.GetTempPath(), "owner-activity-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            File.WriteAllLines(path,
            [
                Line(1, "acceptance", "result=passed reason=older landing"),
                Line(4, "watch-transition", "unclassified internal transition"),
                "malformed JSON",
                Line(3, "host-health", "HOST_HEALTH_DEGRADED reason=newest health"),
                Line(2, "acceptance", "result=failed reason=middle failure")
            ]);
            var harness = new OwnerConsoleHarness();
            var dialogs = new Dialogs();
            var controller = OwnerConsoleControllerFactory.Create(harness.Questions, harness.Answers, dialogs,
                harness.State, harness.Tail, harness.Conductor, harness.DigestReport, harness.Digest, harness.Clock);
            var builder = new OwnerConsoleViewModelBuilder(harness.State, harness.Questions, harness.Liveness, new Epics(), harness.Clock);
            using IApplication app = Terminal.Gui.App.Application.Create();
            using var view = new OwnerConsoleFullScreenView(app, controller, () => Task.CompletedTask);

            var (initial, _) = await OwnerConsoleFullScreenHost.BuildInitialViewModelAsync(builder, path,
                harness.Clock.GetUtcNow(), Epoch.AddSeconds(4), TestContext.Current.CancellationToken);
            view.Render(initial);

            Assert.Equal(2, view.ActivityLines.Count);
            Assert.Contains("failed its tests (the failure reason has not been recorded)", view.ActivityLines[0]);
            Assert.Contains("passed its tests", view.ActivityLines[1]);
            Assert.DoesNotContain(view.ActivityLines, line => line.Contains("newest health", StringComparison.Ordinal));
            Assert.DoesNotContain(view.ActivityLines, line => line.Contains("unclassified", StringComparison.Ordinal));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task StartupShowsDrainOpenedBeforeTheLifecycleHorizon()
    {
        var directory = Directory.CreateTempSubdirectory("owner-startup-drain-");
        try
        {
            var opened = new DateTimeOffset(2026, 12, 8, 23, 59, 30, TimeSpan.Zero);
            var scheduled = Scheduled with { Timestamp = opened };
            var sample = Sample with { Timestamp = opened.AddMinutes(1) };
            var clock = new OwnerConsoleTestClock { Now = opened.AddMinutes(19) };
            using var scene = new OwnerConsoleActivityOutcomeTests.Scene(clock: clock);
            scene.Harness.AddGoal(Goal, "Restart source", AgentRole.Developer);
            var path = Path.Combine(directory.FullName, "conduct-events.log");
            File.WriteAllLines(Path.Combine(directory.FullName, "conduct-events-20261209000020.log"),
                [Conduct(scheduled)]);
            File.WriteAllLines(path, [Conduct(sample)]);
            File.WriteAllText(Path.Combine(directory.FullName, Goal + ".jsonl"), JsonSerializer.Serialize(new
            {
                timestamp = opened.AddSeconds(45), eventType = "TaskDispatched", role = "Developer"
            }) + "\n");

            await using var activity = new OwnerConsoleActivityLoader(path, directory.FullName, clock);
            var startup = new OwnerConsoleStartupLoader(scene.Builder, activity, action => action(), clock);
            var board = OwnerConsoleStartupLoader.LoadingBoard(await scene.Builder.BuildBoardAsync());
            OwnerConsoleViewModel model = board;
            OwnerConsoleActivityLoad? snapshot = null;
            await startup.FillAsync(board, value => { model = value; scene.View.Render(value); },
                new(opened, null, [], 0), value => snapshot = value, TestContext.Current.CancellationToken);

            Assert.NotNull(snapshot);
            Assert.DoesNotContain(scheduled, snapshot.Recent);
            Assert.Equal(sample, Assert.Single(snapshot.Recent, item => item.EventKind == "loop-relaunch"));
            Assert.Equal(new OwnerRestartState(opened, Goal, 1, 0), model.Status.Restart);
            var row = Assert.Single(model.Activity, item => item.Phrase.StartsWith("Restart waiting for"));
            Assert.Contains("1 running worker and 0 live gates", row.Phrase);
            Assert.Equal("b9e566f5", row.GoalPrefix);
            Assert.Single(scene.View.NoticeStrip.Visible, item => item.Source == OwnerConsoleNoticeSource.RestartDrain);
            Assert.Equal(0, snapshot.LandedToday);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void StartupHistoryUsesExistingCapAndKeepsNewestTimestamps()
    {
        var path = Path.Combine(Path.GetTempPath(), "owner-cap-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            // Deliberately reverse log order so the cap must select by timestamp.
            File.WriteAllLines(path, Enumerable.Range(0, OwnerConsoleViewModelBuilder.MaxActivityItems + 3)
                .Reverse().Select(index => Line(index, "acceptance", "result=passed " + index)));

            var history = OwnerConsoleStartupActivity.ReadRecent(path);

            Assert.Equal(OwnerConsoleViewModelBuilder.MaxActivityItems, history.Count);
            Assert.Equal(Epoch.AddSeconds(3), history[0].Timestamp);
            Assert.Equal(Epoch.AddSeconds(OwnerConsoleViewModelBuilder.MaxActivityItems + 2), history[^1].Timestamp);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task MissingEmptyAndUnreadableHistoryDegradeToEmpty()
    {
        var path = Path.Combine(Path.GetTempPath(), "owner-missing-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            Assert.Empty(OwnerConsoleStartupActivity.ReadRecent(path));
            File.WriteAllText(path, string.Empty);
            Assert.Empty(OwnerConsoleStartupActivity.ReadRecent(path));
            using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Empty(OwnerConsoleStartupActivity.ReadRecent(path));
            await using var events = new OwnerConsoleStartupEventSource(path, TimeProvider.System);
            Assert.Null(events.LastActivity); // The host's source construction also tolerates unreadable history.
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LiveAppendDeduplicatesSeededEventsFiltersAndMaintainsCap()
    {
        var first = new OwnerConductEvent(Epoch, "acceptance", "11111111", "result=passed");
        var recent = new List<OwnerConductEvent> { first };
        OwnerConsoleStartupActivity.Append(recent, first with { });
        OwnerConsoleStartupActivity.Append(recent, first with { EventKind = "watch-transition" });
        Assert.Equal(first, Assert.Single(recent));
        foreach (var index in Enumerable.Range(1, OwnerConsoleViewModelBuilder.MaxActivityItems))
            OwnerConsoleStartupActivity.Append(recent, first with { Timestamp = Epoch.AddSeconds(index) });
        Assert.Equal(OwnerConsoleViewModelBuilder.MaxActivityItems, recent.Count);
        Assert.DoesNotContain(first, recent);
        Assert.Equal(Epoch.AddSeconds(OwnerConsoleViewModelBuilder.MaxActivityItems), recent[^1].Timestamp);
    }

    private static string Line(int seconds, string kind, string detail) => JsonSerializer.Serialize(new
    { timestamp = Epoch.AddSeconds(seconds), eventKind = kind, goalId = "11111111", detail });

    private static string Conduct(OwnerConductEvent item) => JsonSerializer.Serialize(new
    { timestamp = item.Timestamp, eventKind = item.EventKind, goalId = item.GoalId, detail = item.Detail });

    private sealed class Epics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string id, CancellationToken token) => Task.FromResult(string.Empty);
    }

    private sealed class Dialogs : IOwnerConsoleDialogs
    {
        public Task<bool> ConfirmAsync(string title, string text) => throw new InvalidOperationException("Startup must not prompt.");
        public Task<string?> PromptTextAsync(string title, string text) => throw new InvalidOperationException("Startup must not prompt.");
        public Task ShowTextAsync(string title, string text) => throw new InvalidOperationException("Startup must not open a dialog.");
    }
}
