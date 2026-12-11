using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test uses its own repository, workspace and attention store.
public sealed class TerminalGoalSweepAttentionResolutionTests : CliCommandTestBase
{
    [Theory]
    [InlineData(GoalStatus.Failed)]
    [InlineData(GoalStatus.Superseded)]
    public async Task ConductStartup_ResolvesAttentionForExistingTerminalGoal(GoalStatus status)
    {
        var root = CreateAcceptanceRepository();
        var workspace = CreateRefinedWorkspace(root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Existing terminal goal", [new TaskSpec(TaskId.New(), "Previous work", AgentRole.Developer)]);
        var active = kernel.CreateGoal("Active goal", [new TaskSpec(TaskId.New(), "Other work", AgentRole.Developer)]);
        kernel.ActivateGoal(active.Id, AgentCatalog.Default().Agents);
        kernel = WithGoalStatus(kernel, goal.Id, status);
        Assert.Equal(status, kernel.GetGoal(goal.Id).Status);
        var repository = new InMemoryTransactionalStateRepository(kernel);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var terminalItem = await store.RaiseAsync(CollaborationItemType.Decision, goal.Id.Value, "Terminal decision", "body", "terminal-decision");
        var activeItem = await store.RaiseAsync(CollaborationItemType.Decision, active.Id.Value, "Active decision", "body", "active-decision");
        Assert.Equal(CollaborationItemStatus.Raised, terminalItem.Status);
        Assert.Equal(CollaborationItemStatus.Raised, activeItem.Status);

        var (_, sweep) = CliPersistentStateRunner.RunConductStartupSweep(
            ["conduct", "--loop", "--max-iterations", "0"], repository, workspace, kernel, currentGoal: null,
            CreateIsolatedCleanupContext(workspace), () => repository.LoadAsync().GetAwaiter().GetResult(), _ => { });

        Assert.NotNull(sweep);
        Assert.Equal(1, sweep.ResolvedAttentionItemCount);
        var resolved = Assert.Single(await store.ListAsync(goal.Id.Value), item => item.Id == terminalItem.Id);
        Assert.Equal(CollaborationItemStatus.Resolved, resolved.Status);
        Assert.Contains(status.ToString(), resolved.Resolution);
        var unchanged = Assert.Single(await store.ListAsync(active.Id.Value), item => item.Id == activeItem.Id);
        Assert.Equal(CollaborationItemStatus.Raised, unchanged.Status);
    }

    [Fact]
    public async Task MergeEvidence_ClosesDecisionAndPreservesExplicitPark()
    {
        var root = CreateAcceptanceRepository();
        var workspace = CreateRefinedWorkspace(root);
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Landed work", AgentRole.Developer);
        var goal = kernel.CreateGoal("Parked goal with landed work", [task]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Completed, "Landed work is done.");
        kernel.ParkGoal(goal.Id, "Operator hold");
        Assert.Equal(GoalStatus.Parked, goal.Status);
        Assert.NotEqual(GoalStatus.Completed, goal.LifecycleStatus);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var decision = await store.RaiseAsync(CollaborationItemType.Decision, goal.Id.Value, "Landed decision", "body", "landed-decision");
        var notice = await store.RaiseAsync(CollaborationItemType.Notice, goal.Id.Value, "Parked notice", "body", "parked-notice");
        Assert.Equal(CollaborationItemStatus.Raised, decision.Status);
        Assert.Equal(CollaborationItemStatus.Raised, notice.Status);
        var evidence = new GoalIntegrationEvidence("integrate-sha", "main-sha", $"Integrate goal/{goal.Id.Value[..8]}");

        var sweep = TerminalGoalSweep.Run(kernel, root, workspace.IntegrationBranch, goal.Id,
            integrationEvidenceResolver: new MergeEvidenceResolver(evidence), attentionStore: store, workspace: workspace);

        Assert.Equal(GoalStatus.Parked, goal.Status);
        Assert.Equal(GoalStatus.Completed, goal.ParkedLifecycleStatus);
        Assert.Equal(1, sweep.TerminalizedGoalCount);
        Assert.Equal(1, sweep.ResolvedAttentionItemCount);
        var items = await store.ListAsync(goal.Id.Value);
        var resolved = Assert.Single(items, item => item.Id == decision.Id);
        Assert.Equal(CollaborationItemStatus.Resolved, resolved.Status);
        Assert.Contains(evidence.IntegrateSha, resolved.Resolution);
        Assert.Equal(CollaborationItemStatus.Raised, Assert.Single(items, item => item.Id == notice.Id).Status);
    }

    [Fact]
    public async Task ConductStartup_MergeEvidenceClosesDecisionAndPersistsExplicitPark()
    {
        var root = CreateAcceptanceRepository();
        var workspace = CreateRefinedWorkspace(root);
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Landed work", AgentRole.Developer);
        var goal = kernel.CreateGoal("Parked goal with landed work", [task]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Completed, "Landed work is done.");
        kernel.ParkGoal(goal.Id, "Operator hold");
        Assert.Equal(GoalStatus.Parked, goal.Status);
        Assert.NotEqual(GoalStatus.Completed, goal.LifecycleStatus);

        RunGit(root, "commit", "--allow-empty", "-m", $"Integrate goal/{goal.Id.Value[..8]}");
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var decision = await store.RaiseAsync(CollaborationItemType.Decision, goal.Id.Value, "Landed decision", "body", "landed-decision");
        var notice = await store.RaiseAsync(CollaborationItemType.Notice, goal.Id.Value, "Parked notice", "body", "parked-notice");
        Assert.Equal(CollaborationItemStatus.Raised, decision.Status);
        Assert.Equal(CollaborationItemStatus.Raised, notice.Status);

        var (_, sweep) = CliPersistentStateRunner.RunConductStartupSweep(
            ["conduct", "--loop", "--max-iterations", "0"], repository, workspace, await repository.LoadAsync(), currentGoal: null,
            CreateIsolatedCleanupContext(workspace), () => repository.LoadAsync().GetAwaiter().GetResult(), _ => { });

        Assert.NotNull(sweep);
        Assert.Equal(1, sweep.TerminalizedGoalCount);
        Assert.Equal(1, sweep.ResolvedAttentionItemCount);
        var persisted = (await repository.LoadAsync()).GetGoal(goal.Id);
        Assert.Equal(GoalStatus.Parked, persisted.Status);
        Assert.Equal(GoalStatus.Completed, persisted.ParkedLifecycleStatus);
        Assert.True(persisted.IsExplicitlyParked);
        var items = await store.ListAsync(goal.Id.Value);
        var resolved = Assert.Single(items, item => item.Id == decision.Id);
        Assert.Equal(CollaborationItemStatus.Resolved, resolved.Status);
        Assert.Contains("goal terminalized from merge evidence", resolved.Resolution);
        Assert.Equal(CollaborationItemStatus.Raised, Assert.Single(items, item => item.Id == notice.Id).Status);
    }

    private sealed class MergeEvidenceResolver(GoalIntegrationEvidence evidence) : IGoalIntegrationEvidenceResolver
    {
        public bool TryResolve(GoalId goalId, out GoalIntegrationEvidence? resolvedEvidence)
        {
            resolvedEvidence = evidence;
            return true;
        }
    }
}
