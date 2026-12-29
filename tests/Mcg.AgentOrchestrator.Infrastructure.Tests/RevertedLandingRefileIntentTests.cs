using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;

// Each test owns its repository, stores and lease. The delivery hook is scoped to its execution context.
public sealed class RevertedLandingRefileIntentTests : CliCommandTestBase
{
    private const string Verb = OperatorIntentVerbs.RevertedLandingRefile;
    private const string RefiledEventPrefix = "ACTIVATION_MAIN_REVERT_REFILED ";
    private const string SourceId = "abcde123000000000000000000000001";
    private const string SourcePrefix = "abcde123";
    private const string Objective = "Add a smoke check for conductor continuity.\n\n## Reusable commits\n- earlier";
    private const string FailedCommit = "1234567890123456789012345678901234567890";
    private const string RevertCommit = "9876543210987654321098765432109876543210";

    [Fact]
    public async Task Supervisor_QueuesOrderedPayloadBeforePushAndRetainsFirstIntent()
    {
        using var repo = new ActivationFailedMainRevertTests.Repository();
        var workspace = repo.Workspace with { LogDirectory = Path.Combine(repo.Workspace.OrchestratorDirectory, "logs") };
        var store = OpenInbox(workspace);
        var reusable = new[] { repo.GoalCommit, repo.FirstParent, repo.GoalCommit };
        var pushedIntents = new List<(string Commit, string? IntentId)>();
        repo.SetPushPolicy(true);

        var revert = new ActivationFailedMainRevert.Result(ActivationFailedMainRevert.Outcome.Reverted,
            RevertCommit, RevertedGoalPrefix: SourcePrefix, ReusableCommits: reusable);
        var supervisor = repo.Supervisor(revert: (_, _, _) => revert, push: (_, commit, _) =>
        {
            var recorded = store.GetByIdempotencyKeyAsync(RevertedLandingRefileIntent.KeyFor(repo.Merge))
                .GetAwaiter().GetResult();
            pushedIntents.Add((commit, recorded?.Id));
            return true;
        }, workspace: workspace);
        repo.RecordReverted(supervisor);
        var first = Assert.Single(await store.ListUnfinishedByVerbAsync(OperatorIntentScopes.Workspace, Verb));
        Assert.Equal(OperatorIntentStatus.Pending, first.Status);
        Assert.Equal($"reverted-landing-refile:{repo.Merge}", first.IdempotencyKey);
        var payload = Assert.IsType<RevertedLandingRefilePayload>(
            JsonSerializer.Deserialize<RevertedLandingRefilePayload>(first.PayloadJson, OperatorIntentJson.Options));
        Assert.Equal(SourcePrefix, payload.RevertedGoalPrefix);
        Assert.Equal(repo.Merge, payload.FailedLandingCommit);
        Assert.Equal(RevertCommit, payload.RevertCommit);
        Assert.Equal<string>(reusable, payload.ReusableCommits);
        Assert.Equal((RevertCommit, first.Id), Assert.Single(pushedIntents));

        revert = revert with { RevertCommit = repo.FirstParent, RevertedGoalPrefix = "12345678", ReusableCommits = [] };
        repo.RecordReverted(supervisor);
        var retained = Assert.Single(await store.ListUnfinishedByVerbAsync(OperatorIntentScopes.Workspace, Verb));
        Assert.Equal(first.Id, retained.Id);
        Assert.Equal(first.PayloadJson, retained.PayloadJson);
        Assert.Equal((repo.FirstParent, first.Id), pushedIntents[1]);
        Assert.DoesNotContain(repo.Lines, line => line.StartsWith("REVERTED_LANDING_REFILE_ENQUEUE_FAILED ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Held", SourcePrefix)]
    [InlineData("NotApplicable", SourcePrefix)]
    [InlineData("Reverted", null)]
    [InlineData("Reverted", "")]
    [InlineData("Reverted", " \t")]
    public async Task Supervisor_IneligibleRevertDoesNotQueue(string status, string? prefix)
    {
        using var repo = new ActivationFailedMainRevertTests.Repository();
        var workspace = repo.Workspace with { LogDirectory = Path.Combine(repo.Workspace.OrchestratorDirectory, "logs") };
        var outcome = Enum.Parse<ActivationFailedMainRevert.Outcome>(status);
        repo.RecordReverted(repo.Supervisor(revert: (_, _, _) => new(outcome, RevertCommit,
            RevertedGoalPrefix: prefix, ReusableCommits: [repo.GoalCommit]), workspace: workspace));

        Assert.Empty(await OpenInbox(workspace).ListUnfinishedByVerbAsync(OperatorIntentScopes.Workspace, Verb));
    }

    [Fact]
    public void Supervisor_ReportsEnqueueFailureBeforeStillPushingRevert()
    {
        using var repo = new ActivationFailedMainRevertTests.Repository();
        repo.SetPushPolicy(true);
        // SQLite cannot open a directory as the inbox database.
        Directory.CreateDirectory(Path.Combine(repo.Workspace.OrchestratorDirectory, SqliteOperatorIntentStore.DatabaseFileName));
        var pushed = new List<(string Commit, bool FailureAlreadyReported)>();
        repo.RecordReverted(repo.Supervisor(
            revert: (_, _, _) => new(ActivationFailedMainRevert.Outcome.Reverted, RevertCommit,
                RevertedGoalPrefix: SourcePrefix, ReusableCommits: [repo.GoalCommit]),
            push: (_, commit, _) =>
            {
                pushed.Add((commit, repo.Lines.Any(line =>
                    line.StartsWith("REVERTED_LANDING_REFILE_ENQUEUE_FAILED ", StringComparison.Ordinal))));
                return true;
            }));

        var failure = Assert.Single(repo.Lines,
            line => line.StartsWith("REVERTED_LANDING_REFILE_ENQUEUE_FAILED ", StringComparison.Ordinal));
        Assert.Contains($"failedCommit={repo.Merge} goal={SourcePrefix} reason=", failure, StringComparison.Ordinal);
        Assert.Equal((RevertCommit, true), Assert.Single(pushed));
    }

    [Theory]
    [InlineData(false, SourceBacklogCoverage.Slice, true)]
    [InlineData(true, SourceBacklogCoverage.Full, true)]
    [InlineData(false, null, true)]
    [InlineData(false, SourceBacklogCoverage.Slice, false)]
    public async Task Apply_UsesCompletedBriefAndOrdinaryEpicAndRecordsNewGoalId(
        bool emptyReusableCommits, SourceBacklogCoverage? sourceCoverage, bool briefNamesBacklogItem)
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var (backlogBrief, itemId, intakeEpicId) = await SeedBacklogBrief(workspace);
        var brief = briefNamesBacklogItem ? backlogBrief : Objective;
        var repository = await SaveGoals(workspace, brief, [(SourceId, GoalStatus.Completed)], (itemId, sourceCoverage));
        var sourceBefore = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(new GoalId(SourceId)));
        // Ordinary sibling filing checks the landing journal for a Completed full-coverage owner.
        GoalOperationJournal.Completed(workspace.ExecutionDirectory, Goal.FromSnapshot(sourceBefore),
            "conductor:land", "Source goal landed before the activation revert.");
        var portfolio = new PortfolioStore(workspace.PortfolioStorePath);
        var sourceEpic = await portfolio.AddEpicAsync("Source goal epic");
        await portfolio.AssignGoalToEpicAsync(SourceId, sourceEpic.Id);
        var store = OpenInbox(workspace);
        string[] reusable = emptyReusableCommits ? [] : ["second", "first", "second"];
        var intent = QueueRefile(store, SourcePrefix.ToUpperInvariant(), reusable);
        var working = new AgentOrchestratorKernel();

        var coordinator = CreateCoordinator(workspace);
        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        var result = Assert.Single(coordinator.ExecuteWorkspacePending(working),
            line => line.StartsWith("OPERATOR_INTENT ", StringComparison.Ordinal));
        var applied = Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));
        Assert.True(result.Contains("result=applied", StringComparison.Ordinal), $"{result}{Environment.NewLine}{applied.Outcome}");
        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        var created = Assert.Single(working.Goals);
        Assert.Contains($"goal={created.Id.Value}.", applied.Outcome, StringComparison.Ordinal);
        Assert.NotEqual(SourceId, created.Id.Value);
        var snapshot = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(created.Id));
        var expected = brief + "\n\n## Reusable commits" +
            (emptyReusableCommits ? "" : "\n- second\n- first\n- second");
        Assert.Equal(expected, snapshot.Objective);
        Assert.Equal(intakeEpicId, (await portfolio.GetGoalMembershipAsync(created.Id.Value))?.EpicId);
        Assert.Equal(itemId, snapshot.SourceBacklogItemId);
        Assert.Equal(sourceCoverage ?? SourceBacklogCoverage.Full, snapshot.SourceBacklogCoverage);
        var source = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(new GoalId(SourceId)));
        Assert.Equal(GoalStatus.WaitingForHuman, source.Status);
        Assert.Equal(brief, source.Objective);
        Assert.Equal(sourceCoverage, source.SourceBacklogCoverage);
        Assert.Equal(2, (await repository.ListGoalIdStatusesAsync()).Count);
        Assert.Empty(await store.ListUnfinishedByVerbAsync(OperatorIntentScopes.Workspace, OperatorIntentVerbs.GoalCreate));
    }

    [Fact]
    public async Task Apply_RecordsRevertEventAndMovesSourceToWaitingForHuman()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var (brief, itemId, _) = await SeedBacklogBrief(workspace);
        var repository = await SaveGoals(workspace, brief, [(SourceId, GoalStatus.Completed)], (itemId, SourceBacklogCoverage.Slice));
        var working = new AgentOrchestratorKernel();
        QueueRefile(OpenInbox(workspace), SourcePrefix, []);

        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        var lines = CreateCoordinator(workspace).ExecuteWorkspacePending(working);

        Assert.Contains(lines, line => line.StartsWith(RefiledEventPrefix, StringComparison.Ordinal));
        var replacement = Assert.Single(working.Goals);
        var source = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(new GoalId(SourceId)));
        Assert.Equal(GoalStatus.WaitingForHuman, source.Status);
        var request = Assert.Single(await repository.ListOpenHumanInputRequestsAsync());
        Assert.Equal(SourceId, request.GoalId);
        Assert.True(HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind));
        Assert.Contains(FailedCommit, request.Question);
        Assert.Contains(RevertCommit, request.Question);
        Assert.Contains(replacement.Id.Value, request.Question);
        var saved = Assert.Single(await repository.SaveGoalSnapshotsWithMergeAsync([new(source, source, [request])]));
        Assert.Equal(GoalSnapshotSaveDisposition.Saved, saved.Disposition);
        AssertSourceEvents(workspace, replacement.Id.Value);
    }

    [Fact]
    public async Task Apply_ReplayedIntentKeepsOneRevertEventAndStatus()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var (brief, itemId, _) = await SeedBacklogBrief(workspace);
        var repository = await SaveGoals(workspace, brief, [(SourceId, GoalStatus.Completed)], (itemId, SourceBacklogCoverage.Slice));
        var store = OpenInbox(workspace);
        var intent = QueueRefile(store, SourcePrefix, []);
        var working = new AgentOrchestratorKernel();
        var coordinator = CreateCoordinator(workspace);
        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        coordinator.ExecuteWorkspacePending(working);
        var replacement = Assert.Single(working.Goals);
        var applied = Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));
        var changed = new RevertedLandingRefilePayload(SourcePrefix, FailedCommit, "other-revert", ["other"]);
        var altered = applied with { PayloadJson = JsonSerializer.Serialize(changed, OperatorIntentJson.Options) };

        foreach (var replay in new[] { applied, altered })
        {
            Assert.True(coordinator.RevertedLandingRefile!.Apply(working, replay, out _, out var id, out _));
            Assert.Equal(replacement.Id.Value, id);
            Assert.Equal(GoalStatus.WaitingForHuman, (await repository.LoadGoalAsync(new GoalId(SourceId)))?.Status);
            Assert.Equal(2, (await repository.ListGoalIdStatusesAsync()).Count);
            AssertSourceEvents(workspace, id);
        }
    }

    private static void AssertSourceEvents(OrchestratorWorkspace workspace, string replacementId)
    {
        var events = File.ReadLines(Path.Combine(workspace.GoalLifecycleEventsDirectory, SourceId + ".jsonl"))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        var revert = Assert.Single(events, entry => entry.GetProperty("eventType").GetString() == "goal-landing-reverted");
        Assert.Equal(SourceId, revert.GetProperty("goalId").GetString());
        Assert.Equal(FailedCommit, revert.GetProperty("failedLandingCommit").GetString());
        Assert.Equal(RevertCommit, revert.GetProperty("revertCommit").GetString());
        Assert.Equal(replacementId, revert.GetProperty("replacementGoalId").GetString());
        var transition = Assert.Single(events, entry => entry.GetProperty("eventType").GetString() == "goal-status-transition");
        Assert.Equal("Completed", transition.GetProperty("from").GetString());
        Assert.Equal("WaitingForHuman", transition.GetProperty("to").GetString());
    }

    [Fact]
    public async Task Apply_EmitsOneRefiledEventNamingFailedCommitPrefixAndNewGoal()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var (brief, itemId, _) = await SeedBacklogBrief(workspace);
        await SaveGoals(workspace, brief, [(SourceId, GoalStatus.Completed)], (itemId, SourceBacklogCoverage.Slice));
        var prefix = SourcePrefix.ToUpperInvariant();
        QueueRefile(OpenInbox(workspace), prefix, []);
        var working = new AgentOrchestratorKernel();

        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        var lines = CreateCoordinator(workspace).ExecuteWorkspacePending(working);

        var created = Assert.Single(working.Goals);
        var refiled = Assert.Single(lines, line => line.StartsWith(RefiledEventPrefix, StringComparison.Ordinal));
        Assert.Equal($"{RefiledEventPrefix}failedCommit={FailedCommit} revertedGoal={prefix} newGoal={created.Id.Value}", refiled);
    }

    [Fact]
    public async Task Apply_AppliedOutcomeAndResultLineNameNewGoal()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var (brief, itemId, _) = await SeedBacklogBrief(workspace);
        await SaveGoals(workspace, brief, [(SourceId, GoalStatus.Completed)], (itemId, SourceBacklogCoverage.Slice));
        var store = OpenInbox(workspace);
        var intent = QueueRefile(store, SourcePrefix, []);
        var working = new AgentOrchestratorKernel();

        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        var lines = CreateCoordinator(workspace).ExecuteWorkspacePending(working);

        var created = Assert.Single(working.Goals);
        var applied = Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));
        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.Contains($"goal={created.Id.Value}.", applied.Outcome, StringComparison.Ordinal);
        var result = Assert.Single(lines, line => line.StartsWith("OPERATOR_INTENT ", StringComparison.Ordinal));
        Assert.Equal($"OPERATOR_INTENT id={intent.Id} verb={Verb} scope=workspace result=applied goal={created.Id.Value}", result);
    }

    [Fact]
    public async Task Apply_BriefOnlyBacklogReferenceDoesNotClaimCoverage()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var (brief, _, _) = await SeedBacklogBrief(workspace);
        var repository = await SaveGoals(workspace, brief, [(SourceId, GoalStatus.Completed)]);
        var store = OpenInbox(workspace);
        var intent = QueueRefile(store, SourcePrefix, []);
        var working = new AgentOrchestratorKernel();

        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        Assert.Contains("result=rejected", Assert.Single(CreateCoordinator(workspace).ExecuteWorkspacePending(working)),
            StringComparison.Ordinal);
        var rejected = Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        Assert.Contains("A source backlog item link requires --backlog-coverage full or slice.", rejected.Outcome,
            StringComparison.Ordinal);
        Assert.Empty(working.Goals);
        Assert.Equal(SourceId, Assert.Single(await repository.ListGoalIdStatusesAsync()).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_NoBacklogEpicUsesCompletedGoalsEpic(bool hasBacklogItem)
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var item = hasBacklogItem
            ? await new BacklogStore(workspace.BacklogStorePath).AddAsync("Add a conductor continuity smoke check")
            : null;
        var brief = item is null ? Objective : $"(backlog {item.Id[..8]}) {Objective}";
        var repository = await SaveGoals(workspace, brief, [(SourceId, GoalStatus.Completed)],
            item is null ? null : (item.Id, SourceBacklogCoverage.Slice));
        var portfolio = new PortfolioStore(workspace.PortfolioStorePath);
        var sourceEpic = await portfolio.AddEpicAsync("Source goal epic");
        await portfolio.AssignGoalToEpicAsync(SourceId, sourceEpic.Id);
        var store = OpenInbox(workspace);
        var intent = QueueRefile(store, SourcePrefix, []);
        var working = new AgentOrchestratorKernel();

        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        var result = Assert.Single(CreateCoordinator(workspace).ExecuteWorkspacePending(working),
            line => line.StartsWith("OPERATOR_INTENT ", StringComparison.Ordinal));
        Assert.Contains("result=applied", result, StringComparison.Ordinal);
        var created = Assert.Single(working.Goals);
        var applied = Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));
        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.Contains($"goal={created.Id.Value}.", applied.Outcome, StringComparison.Ordinal);
        Assert.Equal(sourceEpic.Id, (await portfolio.GetGoalMembershipAsync(created.Id.Value))?.EpicId);
        var snapshot = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(created.Id));
        Assert.Equal(item?.Id, snapshot.SourceBacklogItemId);
        Assert.Equal(item is null ? (SourceBacklogCoverage?)null : SourceBacklogCoverage.Slice, snapshot.SourceBacklogCoverage);
    }

    [Theory]
    [InlineData("missing", "reverted-landing-refile-goal-missing", $"prefix={SourcePrefix}")]
    [InlineData("ambiguous", "reverted-landing-refile-goal-ambiguous", $"prefix={SourcePrefix}")]
    [InlineData("active", "reverted-landing-refile-goal-not-completed", $"prefix={SourcePrefix} status=Active")]
    [InlineData("no-epic", "reverted-landing-refile-goal-epic-missing", $"goal={SourceId} backlogItem=none")]
    public async Task Apply_RejectsIneligibleSourceWithoutCreatingGoal(string source, string code, string diagnostic)
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        (string Id, GoalStatus Status)[] goals = source switch
        {
            "ambiguous" => [(SourceId, GoalStatus.Completed), (SourceId[..^1] + "2", GoalStatus.Active)],
            "active" => [(SourceId, GoalStatus.Active)],
            "no-epic" => [(SourceId, GoalStatus.Completed)],
            _ => []
        };
        var repository = await SaveGoals(workspace, Objective, goals);
        foreach (var goal in goals)
            File.Delete(Path.Combine(workspace.GoalLifecycleEventsDirectory, goal.Id + ".jsonl"));

        var store = OpenInbox(workspace);
        var intent = QueueRefile(store, SourcePrefix, []);
        var working = new AgentOrchestratorKernel();
        var coordinator = CreateCoordinator(workspace);

        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        var lines = coordinator.ExecuteWorkspacePending(working);
        Assert.DoesNotContain(lines, line => line.StartsWith(RefiledEventPrefix, StringComparison.Ordinal));
        Assert.Contains("result=rejected", Assert.Single(lines), StringComparison.Ordinal);
        var rejected = Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        using var outcome = JsonDocument.Parse(rejected.Outcome!);
        Assert.Equal(code, outcome.RootElement.GetProperty("code").GetString());
        Assert.Equal(diagnostic, outcome.RootElement.GetProperty("diagnostic").GetString());
        Assert.Empty(coordinator.ExecuteWorkspacePending(working));
        Assert.Empty(working.Goals);
        var remaining = await repository.ListGoalIdStatusesAsync();
        if (Directory.Exists(workspace.GoalLifecycleEventsDirectory))
            Assert.Empty(Directory.EnumerateFiles(workspace.GoalLifecycleEventsDirectory, "*.jsonl").SelectMany(File.ReadLines));
        Assert.Equal(goals.Select(goal => (goal.Id, goal.Status.ToString())),
            remaining.Select(goal => (goal.Id, goal.Status)).OrderBy(goal => goal.Id));
    }

    [Theory]
    [InlineData("{", "reason=invalid-json")]
    [InlineData("{\"revertedGoalPrefix\":\"abcde123\",\"failedLandingCommit\":\"1234567890123456789012345678901234567890\",\"revertCommit\":\"present\"}",
        "reason=missing-field")]
    public async Task Apply_RejectsInvalidPayloadWithoutCreatingGoal(string json, string diagnostic)
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var repository = await SaveGoals(workspace, Objective, [(SourceId, GoalStatus.Completed)]);
        var store = OpenInbox(workspace);
        var intent = await store.EnqueueAsync(new(Guid.NewGuid().ToString("N"), RevertedLandingRefileIntent.KeyFor(FailedCommit),
            Verb, OperatorIntentScopes.Workspace, null, json, [], "test", "test", "test", DateTimeOffset.UtcNow));

        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        var working = new AgentOrchestratorKernel();
        var lines = CreateCoordinator(workspace).ExecuteWorkspacePending(working);
        Assert.DoesNotContain(lines, line => line.StartsWith(RefiledEventPrefix, StringComparison.Ordinal));
        Assert.Contains("result=rejected", Assert.Single(lines), StringComparison.Ordinal);
        var rejected = Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        using var outcome = JsonDocument.Parse(rejected.Outcome!);
        Assert.Equal("reverted-landing-refile-payload-invalid", outcome.RootElement.GetProperty("code").GetString());
        Assert.Equal(diagnostic, outcome.RootElement.GetProperty("diagnostic").GetString());
        Assert.Empty(working.Goals);
        Assert.Equal(SourceId, Assert.Single(await repository.ListGoalIdStatusesAsync()).Id);
    }

    [Theory]
    [InlineData("other-goal=1234")]
    [InlineData("goal= ; detail=missing")]
    public async Task Apply_RejectsIntakeSummaryWithoutGoalId(string summary)
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        await SaveGoals(workspace, Objective, [(SourceId, GoalStatus.Completed)]);
        var store = OpenInbox(workspace);
        var intent = QueueRefile(store, SourcePrefix, []);
        var coordinator = new OperatorIntentCoordinator(store)
        {
            RevertedLandingRefile = new(workspace, new FixedSummaryIntake(summary))
        };

        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        var lines = coordinator.ExecuteWorkspacePending(new AgentOrchestratorKernel());

        Assert.Equal(
            $"OPERATOR_INTENT id={intent.Id} verb={Verb} scope=workspace result=rejected reason=REVERTED_LANDING_REFILE_GOAL_ID_MISSING",
            Assert.Single(lines));
        var rejected = Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
    }

    [Fact]
    public async Task Apply_RecoversAfterCommitAndRepeatedTicksKeepOneNewGoal()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var (brief, itemId, _) = await SeedBacklogBrief(workspace);
        var repository = await SaveGoals(workspace, brief, [(SourceId, GoalStatus.Completed)],
            (itemId, SourceBacklogCoverage.Slice));
        var store = OpenInbox(workspace);
        var intent = QueueRefile(store, SourcePrefix, ["reusable"]);
        var working = new AgentOrchestratorKernel();
        using (ConductorLoopLease.Acquire(workspace.OrchestratorDirectory))
        using (GoalCreationSideEffectDelivery.UseBeforeEffectDelivery(_ => throw new IOException("interrupted acknowledgement")))
        {
            var coordinator = CreateCoordinator(workspace);
            var lines = coordinator.ExecuteWorkspacePending(working);
            Assert.DoesNotContain(lines, line => line.StartsWith(RefiledEventPrefix, StringComparison.Ordinal));
            Assert.Contains("result=deferred", Assert.Single(lines), StringComparison.Ordinal);
        }
        var firstId = Assert.Single(working.Goals).Id.Value;
        Assert.Equal(OperatorIntentStatus.Claimed, (await store.GetAsync(intent.Id))?.Status);
        var receipt = Assert.IsType<GoalIntakeRequestRecord>(
            new GoalIntakeRequestStore(workspace.SqliteStatePath).Get($"reverted-landing-refile-{FailedCommit}"));
        Assert.Equal(GoalIntakeRequestStates.Created, receipt.State);
        Assert.Equal(firstId, receipt.GoalId);

        using var lease = ConductorLoopLease.Acquire(workspace.OrchestratorDirectory);
        var recoveredKernel = new AgentOrchestratorKernel();
        var recovered = CreateCoordinator(workspace);
        var recoveredLines = recovered.ExecuteWorkspacePending(recoveredKernel);
        var refiled = Assert.Single(recoveredLines, line => line.StartsWith(RefiledEventPrefix, StringComparison.Ordinal));
        Assert.Equal($"{RefiledEventPrefix}failedCommit={FailedCommit} revertedGoal={SourcePrefix} newGoal={firstId}", refiled);
        var result = Assert.Single(recoveredLines, line => line.StartsWith("OPERATOR_INTENT ", StringComparison.Ordinal));
        Assert.Equal($"OPERATOR_INTENT id={intent.Id} verb={Verb} scope=workspace result=applied-recovered goal={firstId}", result);
        Assert.Equal(firstId, Assert.Single(recoveredKernel.Goals).Id.Value);
        var applied = Assert.IsType<OperatorIntentRecord>(await store.GetAsync(intent.Id));
        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.Contains($"goal={firstId}.", applied.Outcome, StringComparison.Ordinal);
        Assert.Empty(recovered.ExecuteWorkspacePending(recoveredKernel));
        var replay = QueueRefile(store, SourcePrefix, ["reusable"]);
        Assert.Equal(applied.Id, replay.Id);
        Assert.Equal(applied.Outcome, replay.Outcome);
        Assert.Empty(recovered.ExecuteWorkspacePending(recoveredKernel));
        Assert.Equal(firstId, Assert.Single(await repository.ListGoalIdStatusesAsync(), goal => goal.Id != SourceId).Id);
        Assert.Equal(GoalStatus.WaitingForHuman, (await repository.LoadGoalAsync(new GoalId(SourceId)))?.Status);
        AssertSourceEvents(workspace, firstId);
    }

    private sealed class FixedSummaryIntake(string summaryText) : IRevertedLandingGoalIntake
    {
        public bool Apply(AgentOrchestratorKernel kernel, string requestKey,
            Func<RevertedLandingIntakeSource> resolveSource, out string summary)
        {
            summary = summaryText;
            return false;
        }
    }

    private static OperatorIntentCoordinator CreateCoordinator(OrchestratorWorkspace workspace) =>
        OperatorIntentCoordinator.CreateDefault(workspace,
            new GoalCreationOperatorIntentHandler(workspace, new CliGoalIntentConstruction()));

    private static OperatorIntentRecord QueueRefile(SqliteOperatorIntentStore store, string prefix, string[] reusable) =>
        RevertedLandingRefileIntent.Enqueue(store, new(prefix, FailedCommit, RevertCommit, reusable), DateTimeOffset.UtcNow);

    private static SqliteOperatorIntentStore OpenInbox(OrchestratorWorkspace workspace) =>
        SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);

    private static async Task<(string Brief, string ItemId, string EpicId)> SeedBacklogBrief(OrchestratorWorkspace workspace)
    {
        var item = await new BacklogStore(workspace.BacklogStorePath).AddAsync("Add a conductor continuity smoke check");
        var epicId = SeedCreationEpic(workspace, item.Id);
        return ($"(backlog {item.Id[..8]}) {Objective}", item.Id, epicId);
    }

    private static async Task<SqliteOrchestratorStateRepository> SaveGoals(
        OrchestratorWorkspace workspace, string brief, IReadOnlyList<(string Id, GoalStatus Status)> goals,
        (string ItemId, SourceBacklogCoverage? Coverage)? sourceLink = null)
    {
        var repository = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var template = kernel.ExportGoalSnapshot(kernel.CreateGoal(brief).Id);
        var snapshot = new OrchestratorSnapshot(goals.Select(goal => template with
        {
            Id = goal.Id,
            Status = goal.Status,
            Timeline = template.Timeline.Select(entry => entry with { GoalId = goal.Id }).ToArray(),
            SourceBacklogItemId = sourceLink?.ItemId,
            SourceBacklogCoverage = sourceLink?.Coverage,
            // Task ids are workspace-unique.
            Tasks = template.Tasks.Select(task => task with { Id = Guid.NewGuid().ToString("N") }).ToArray()
        }).ToArray(), []);
        await repository.SaveAsync(AgentOrchestratorKernel.FromSnapshot(snapshot));
        return repository;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("refile-intent-").FullName;
        public void Dispose() => SharedTestSupport.RemoveTempDirectory(Path);
    }
}
