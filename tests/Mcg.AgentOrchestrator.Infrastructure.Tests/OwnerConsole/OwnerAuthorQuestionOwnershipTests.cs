using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static OwnerStatusPresenterRestartTests;

// Parallel-safe: the SQLite files and clocks belong to each test.
public sealed class OwnerAuthorQuestionOwnershipTests
{
    [Fact]
    public async Task Clarification_TracksAuthorDrainHoldAndWorkspaceDisablement()
    {
        const string text = "Which scope applies?";
        const string reason = "model-ask-owner";
        var token = TestContext.Current.CancellationToken;
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var clock = new OwnerConsoleTestClock { Now = Sample.Timestamp };
            var harness = new OwnerConsoleHarness(clock);
            var goal = harness.AddGoal(OwnerStatusPresenterRestartTests.Goal, "Scope", AgentRole.Developer);
            var db = Path.Combine(root, "state.db");
            StateDbMigrations.EnsureUpToDate(db);
            var repository = new SqliteOrchestratorStateRepository(db);
            var item = await CollaborationItemStore.ForDirectory(root).RaiseAsync(CollaborationItemType.Clarification,
                goal.Id.Value, text, "Question: " + text, SpecClarificationKey.Build(goal.Id, "scope"), cancellationToken: token);
            var initial = harness.Kernel.ExportSnapshot();
            var enabled = true;
            var version = 0;
            var goalLoads = new List<int>();
            var source = new OwnerQuestionReadModel(new EmptyOwnerConsoleStateQueries(db), root,
                changeMarker: () => version.ToString(), stateMarker: () => version.ToString(),
                goalSnapshotsLoaded: goalLoads.Add, authorEnabled: () => enabled);
            var builder = Builder(harness, source);
            var detector = new OwnerConsoleNotificationDetector(new());
            await SaveWithHoldAsync(null);
            detector.Detect(null, new OwnerConsoleViewModel(new(ConductorLiveness.NotRunning, 0, 0, 0, null, 0),
                [], [], []), clock.Now, OwnerConsoleBellTiers.All);

            var author = await ReadAsync([]);
            Assert.Equal("Author has: b9e566f5 Which scope applies?", Question(author).Phrase);
            Assert.Contains("You can answer before the Author does.", OwnerActivityExplanation.Explain(Question(author), author.Decisions));
            Assert.Equal(item.Id, Assert.Single(author.Decisions).Id);
            Assert.Equal(0, author.Status.LiveDecisions);
            Assert.Empty(detector.Detect(author with { Decisions = [] }, author, clock.Now, OwnerConsoleBellTiers.All));
            Assert.Empty(detector.Detect(author, author, clock.Now.AddHours(1), OwnerConsoleBellTiers.All));

            var paused = await ReadAsync([Scheduled, Sample]);
            Assert.Equal("Author paused for restart: b9e566f5 Which scope applies?", Question(paused).Phrase);
            Assert.Equal(0, paused.Status.LiveDecisions);

            await SaveWithHoldAsync("unrelated-item");
            var unrelated = await ReadAsync([]);
            Assert.Equal(Question(author).Phrase, Question(unrelated).Phrase);
            Assert.Equal(0, unrelated.Status.LiveDecisions);

            await SaveWithHoldAsync(item.Id);
            var transferred = await ReadAsync([]);
            var owned = Question(transferred);
            Assert.Equal("Needs you: b9e566f5 Which scope applies?", owned.Phrase);
            Assert.Contains("Author reason: " + reason, owned.Why);
            Assert.Contains("Author reason: " + reason, OwnerActivityExplanation.Explain(owned, transferred.Decisions));
            Assert.Equal(1, transferred.Status.LiveDecisions);
            Assert.Equal([OwnerConsoleNotificationTier.Decision],
                detector.Detect(unrelated, transferred, clock.Now, OwnerConsoleBellTiers.All));

            await SaveWithHoldAsync(null);
            var cached = await ReadAsync([]);
            Assert.Equal(0, cached.Status.LiveDecisions);
            enabled = false; // Only policy changed. Reuse the same state and collaboration snapshot.
            var disabled = await ReadAsync([Scheduled, Sample]);
            Assert.Equal(owned.Phrase, Question(disabled).Phrase);
            Assert.DoesNotContain("Author reason:", Question(disabled).Why);
            Assert.Equal(1, disabled.Status.LiveDecisions);
            Assert.Empty(goalLoads);

            Task<OwnerConsoleViewModel> ReadAsync(IReadOnlyList<OwnerConductEvent> events) =>
                builder.BuildAsync(new(Opened, Sample.Timestamp, events, 0), token);

            async Task SaveWithHoldAsync(string? target)
            {
                var hold = target is null ? null : new GoalHoldSnapshot("author-hold", "author-owner-question",
                    $"author-owner-question item=Clarification:{target} reason={reason} question={text} recommendation=Keep scope", Opened);
                await repository.SaveAsync(AgentOrchestratorKernel.FromSnapshot(initial with
                {
                    Goals = [initial.Goals.Single() with { CurrentHold = hold }]
                }), token);
                version++;
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData(HumanWaitKind.SpecClarification, true)]
    [InlineData(HumanWaitKind.PlannerPrerequisiteEvidence, true)]
    [InlineData(HumanWaitKind.Other, false)]
    public async Task HumanInput_FollowsAuthorOfferPredicate(HumanWaitKind kind, bool authorPending)
    {
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var harness = new OwnerConsoleHarness();
            var goal = harness.AddGoal(OwnerStatusPresenterRestartTests.Goal, "Scope", AgentRole.Developer);
            var task = goal.Tasks.Single();
            var request = harness.Kernel.RequestHumanInput(goal.Id, task.Id, "Which scope applies?", kind);
            Assert.Equal(WorkTaskStatus.WaitingForHuman, task.Status);

            var model = await Builder(harness, new OwnerQuestionReadModel(harness.State, root))
                .BuildAsync(new(Opened, null, [], 0), TestContext.Current.CancellationToken);

            var decision = Assert.Single(model.Decisions);
            Assert.Equal(request.Id.Value, decision.Id);
            Assert.Equal(authorPending, decision.AuthorPending);
            Assert.Equal(authorPending ? 0 : 1, model.Status.LiveDecisions);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static OwnerConsoleActivityItem Question(OwnerConsoleViewModel model) =>
        Assert.Single(model.Activity, row => row.Kind == "owner-question");
}
