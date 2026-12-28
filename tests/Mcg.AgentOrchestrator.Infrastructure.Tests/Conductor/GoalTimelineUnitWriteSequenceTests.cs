using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalTimelineUnitWriteSequenceTests
{
    [Fact]
    public void ReloadAfterCheckpointOnlyCarriesLaterAppends()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Reload committed intent");
        var stored = kernel.ExportSnapshot();
        var saved = Assert.Single(stored.Goals);
        Assert.NotEmpty(goal.PendingTimeline);
        saved.AcknowledgeTimeline?.Invoke();

        kernel.RefreshTrackedGoals(stored);
        var changed = new HashSet<GoalId>();
        GoalKernelChange.IncludePendingTimeline(kernel, changed);
        Assert.Empty(changed);

        kernel.RecordGoalPolicyDecision(goal.Id, "After checkpoint");
        var later = Assert.Single(kernel.GetGoal(goal.Id).PendingTimeline);
        kernel.RefreshTrackedGoals(stored);
        Assert.Same(later, Assert.Single(kernel.GetGoal(goal.Id).PendingTimeline));
    }

    [Fact]
    public async Task CancelledRefreshCheckpointsPendingTimelineAfterEviction()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var workspace = OrchestratorWorkspace.ForDirectory(Path.GetDirectoryName(fixture.DatabasePath)!);
        StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var id = CreateGoal(kernel, "cancel").Id;
        await repository.SaveAsync(kernel);
        var external = await repository.LoadAsync();
        external.CancelGoal(id, "Operator cancelled");
        await repository.SaveAsync(external);
        kernel.RecordGoalPolicyDecision(id, "Decision before refresh");
        kernel.RecordGoalPolicyDecision(id, "Second decision before refresh");
        var pending = kernel.GetGoal(id).PendingTimeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        Assert.Equal(2, pending.Length);
        kernel.RefreshTrackedGoals((await repository.LoadAsync()).ExportSnapshot());
        Assert.Empty(kernel.Goals);

        var changed = new HashSet<GoalId>();
        GoalKernelChange.IncludePendingTimeline(kernel, changed);
        var requests = CliPersistentStateRunner.BuildConductLoopCheckpointRequests(kernel, changed,
            new Dictionary<string, GoalSnapshot>(), repository, workspace.SqliteStatePath, true, out var holds);
        Assert.Empty(holds);
        var result = Assert.Single(await repository.CheckpointGoalSnapshotsAsync(requests));
        Assert.True(result.IsDurable);
        CliPersistentStateRunner.RebaseCheckpointAfterDurableSave(kernel, result.SaveResult!);
        Assert.Empty(kernel.Goals);
        Assert.Empty(kernel.RefreshState.TerminalWrites);
        var stored = (await repository.LoadAsync()).GetGoal(id);
        Assert.Equal(GoalStatus.Cancelled, stored.Status);
        var timeline = stored.Timeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        Assert.Equal(pending, timeline.TakeLast(pending.Length).ToArray());
        var writer = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory);
        Assert.Empty(StateLogDivergenceComparer.Compare(timeline, GoalTimelineUnitWriteTestSupport.Read(writer, id)).Items);
    }

    [Theory]
    [InlineData("background")]
    [InlineData("train")]
    [InlineData("revision")]
    [InlineData("park")]
    [InlineData("abandon")]
    [InlineData("supersede")]
    [InlineData("evidence")]
    public async Task CheckpointAndReload(string scenario)
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var workspace = OrchestratorWorkspace.ForDirectory(Path.GetDirectoryName(fixture.DatabasePath)!);
        StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var recovery = scenario == "evidence" ? new ConductorFindingEvidenceLoopFixture() : null;
        var kernel = recovery?.Kernel ?? new AgentOrchestratorKernel();
        var goal = recovery?.Goal ?? CreateGoal(kernel, scenario);
        var id = goal.Id;
        var task = recovery is null ? Assert.Single(goal.Tasks) : goal.Tasks.Single(item => item.Id == recovery.ReviewerId);
        var writer = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory);
        kernel.SetEventWriter(writer);
        if (scenario is "background" or "train") ConductorBatchLoopTestsShared.PassVerification(kernel, goal, task);
        if (scenario == "park") kernel.RequestHumanInput(id, task.Id, "Which feed?");
        await repository.SaveAsync(kernel);
        var baseline = kernel.ExportGoalSnapshot(id);
        var operatorEntries = new List<StateLogEntry>();

        async Task ExecuteVerb(string[] args, ProgressKind kind)
        {
            IReadOnlyList<AgentDefinition> agents = ConductorBatchLoopTestsShared.DefaultAgents();
            var profiles = WorkerProfileCatalog.Default();
            Goal? current = null;
            InfrastructureTestSupport.CaptureConsole(() => Assert.True(CliPersistentStateRunner.ExecuteCommand(
                args, repository, workspace, ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref current)));
            kernel = await repository.LoadAsync();
            kernel.SetEventWriter(writer);
            goal = kernel.GetGoal(id);
            var additions = goal.Timeline.Skip(baseline.Timeline.Count).ToArray();
            Assert.Contains(additions, entry => entry.Kind == kind);
            if (scenario is "abandon" or "supersede")
            {
                Assert.Contains(additions, entry => entry.Kind == ProgressKind.TaskCancelled && entry.TaskId == task.Id);
                Assert.Contains(additions, entry => entry.Kind == ProgressKind.GoalPolicyDecision);
            }
            operatorEntries.AddRange(additions.Select(StateLogEntry.FromProgressEvent));
            baseline = kernel.ExportGoalSnapshot(id);
        }

        switch (scenario)
        {
            case "background":
                StartBackgroundAcceptance(kernel, goal, Path.GetDirectoryName(fixture.DatabasePath)!);
                Assert.Equal(GoalStatus.Verifying, goal.Status);
                break;
            case "train":
                AttributeRed(kernel, goal, "first");
                Assert.True(kernel.RestoreVerifiedForClassifiedAcceptanceFailure(id, "re-admit"));
                AttributeRed(kernel, goal, "second");
                Assert.Collection(goal.PendingTimeline.Where(entry => entry.Message.StartsWith("merge train RED attributed", StringComparison.Ordinal)),
                    first => Assert.Contains("first", first.Message), second => Assert.Contains("second", second.Message));
                break;
            case "revision":
                var version = goal.AuthoritativeBrief.Version;
                kernel.ReportTaskProgress(id, task.Id, WorkTaskStatus.Running, "planner API round");
                kernel.ReviseGoalBrief(id, "Plan the revised inventory import");
                Assert.True(PlannerRoundRecovery.TryRequeueObsoleteBriefCompletion(kernel, goal, task, version));
                Assert.Contains(goal.PendingTimeline, entry => entry.Kind == ProgressKind.TaskNote);
                break;
            case "park":
                await ExecuteVerb(["park-goal", id.Value, "wait for feed", "--confirm-goal-park"], ProgressKind.GoalPolicyDecision);
                await ExecuteVerb(["unpark-goal", id.Value, "feed selected", "--confirm-goal-unpark"], ProgressKind.GoalPolicyDecision);
                break;
            case "abandon":
                await ExecuteVerb(["abandon-goal", id.Value, "withdraw", "--confirm-goal-abandon"], ProgressKind.GoalCancelled);
                break;
            case "supersede":
                await ExecuteVerb(["supersede-goal", id.Value, "replacement", "--confirm-goal-stop"], ProgressKind.GoalSuperseded);
                break;
            case "evidence":
                Assert.Equal(WorkTaskStatus.Failed, task.Status);
                recovery!.CreateDriver().AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);
                Assert.Equal(1, recovery.FocusedRuns);
                Assert.Contains(goal.PendingTimeline, entry => entry.Kind == ProgressKind.FindingEvidenceRequestRecorded);
                break;
        }

        if (operatorEntries.Count > 0)
            kernel.RecordGoalPolicyDecision(id, "Checkpoint after operator transition");
        var expected = goal.PendingTimeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        Assert.NotEmpty(expected);
        var before = GoalTimelineUnitWriteTestSupport.Read(writer, id);
        Assert.DoesNotContain(before, line => expected.Contains(line.Entry));
        var changed = new HashSet<GoalId>();
        GoalKernelChange.IncludePendingTimeline(kernel, changed);
        Assert.Equal(id, Assert.Single(changed));
        var requests = CliPersistentStateRunner.BuildConductLoopCheckpointRequests(kernel, changed,
            new Dictionary<string, GoalSnapshot> { [id.Value] = baseline }, repository, workspace.SqliteStatePath,
            true, out var holds);
        Assert.Empty(holds);
        var results = await repository.CheckpointGoalSnapshotsAsync(requests);
        var result = Assert.Single(results);
        Assert.True(result.IsDurable);
        CliPersistentStateRunner.RebaseCheckpointAfterDurableSave(kernel, result.SaveResult!);
        Assert.Empty(kernel.GetGoal(id).PendingTimeline);
        var stored = (await repository.LoadAsync()).GetGoal(id).Timeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        var logged = GoalTimelineUnitWriteTestSupport.Read(writer, id);
        foreach (var entry in operatorEntries.Concat(expected))
        {
            Assert.Contains(entry, stored);
            Assert.Single(logged, line => line.Entry == entry);
        }
        var report = StateLogDivergenceComparer.Compare(stored, logged);
        Assert.Equal((0, 0, 0), (report.Lost, report.StoredOnly, report.Repeated));
    }

    private static Goal CreateGoal(AgentOrchestratorKernel kernel, string scenario)
    {
        var agents = ConductorBatchLoopTestsShared.DefaultAgents();
        if (scenario != "revision")
            return GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, agents, "Import an inventory");

        var goal = kernel.CreateGoal("Plan the inventory import",
            [new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner, "Validate the plan")]);
        kernel.ActivateGoal(goal.Id, agents);
        return goal;
    }

    private static void StartBackgroundAcceptance(AgentOrchestratorKernel kernel, Goal goal, string root)
    {
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(root, "attempts"), TrunkBranchName.Default,
            isProcessAlive: _ => true,
            launchOwnedProcess: _ => new ConductorParallelAcceptanceOwnedProcessLaunchResult(4242));
        var driver = new ConductorDriver(
            _ => GoalLifecycleFacts.None, () => 0, _ => root, _ => DispatchStartOutcome.Started(),
            null, null, _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
            null, null, null, null, null,
            _ => new GoalWorktreeRebaseResult(GoalWorktreeRebaseStatus.AlreadyFastForwardable,
                "goal/test", "Already fast-forwardable", [], null),
            (_, _) => throw new InvalidOperationException("Unexpected landing"),
            null, _ => { }, _ => new GoalWorktreeRemoveResult("Workspace cleaned up.", null, [], null),
            (_, _, _) => { }, _ => ChangeRiskTier.DocsOnly,
            runAcceptanceVerificationWithLease: (_, _, _, _) => throw new InvalidOperationException("Unexpected inline gate"),
            parallelAcceptanceAttemptCoordinator: coordinator);
        driver.BeginTick(kernel, 1);
        var result = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Conservative);
        Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.True(coordinator.HasLiveAttempt(goal.Id.Value));
    }

    private static void AttributeRed(AgentOrchestratorKernel kernel, Goal goal, string receiptId)
    {
        var sha = new string('a', 40);
        var member = new MergeTrainMemberBinding(goal.Id, sha, sha, [], [], default, default!, "ready", "", sha);
        var identity = MergeTrainIdentity.Create([member, member with { GoalId = GoalId.New() }], sha, sha, "manifest");
        var receipt = new MergeTrainReceipt(receiptId, identity, MergeTrainGateOutcome.Failed, DateTimeOffset.UtcNow,
            1, ["check"], 1, []);
        MergeTrainAttributedFailure.Apply(receipt, member, goal, "reproduction", 3, [], _ => Assert.Fail("Unexpected ejection"),
            (candidate, checks, branch, main, attribution, attestation) =>
                kernel.RecordAcceptanceFailure(candidate.Id, checks, branch, main, attribution, attestation),
            (target, reason) => kernel.RouteRecordedAcceptanceFailure(target, reason), [new AcceptanceTrxFailure("Inventory.Import.Tests.Apply", "Failed", "red", null)]);
    }
}
