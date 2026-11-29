using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class CliAcceptanceTreeOutputStoreBudgetTests : GoalWorktreeTestBase
{
    [Fact]
    public void ManualAcceptance_DefaultWorkspacePassesZeroBudgetToGate()
    {
        var root = CreateReducedAcceptanceCohortRepository();
        try
        {
            var registry = new OrchestratorProjectRegistry(Path.Combine(root, ".orchestrator", "test-registry"));
            var workspace = OrchestratorWorkspace.ForDirectory(root, root, OrchestratorWorkspace.DefaultTenantName, registry)
                with { IntegrationBranch = "main" };
            Assert.Null(workspace.ProjectHomeDirectoryOrNull);
            var policy = ConductorAutonomyPolicy.Conservative with { TreeOutputStoreMaxBytes = 0 };
            File.WriteAllText(Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json"), policy.ToJson());

            var kernel = new AgentOrchestratorKernel();
            var goal = CreateCompletedGoal(kernel, "Verify manual acceptance cache policy", root);
            var checkout = GoalWorktrees.Ensure(root, goal.Id);
            File.WriteAllText(Path.Combine(checkout, "feature.txt"), "goal work");
            RunGit(checkout, "add", "feature.txt");
            RunGit(checkout, "commit", "-m", "Goal work");

            var cleanup = CreateIsolatedCleanupContext(root);
            var verifier = new BudgetRecordingVerifier(cleanup.Hooks.BuildStorageRoot!);
            var context = new CliExecutionContext(kernel, workspace, new InMemoryModelProviderRegistry([]),
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), goal)
            {
                AcceptanceVerifier = verifier,
                CleanupContext = cleanup,
                StableSlotSelector = (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(
                    cleanup.Hooks.BuildStorageRoot!.RootPath)
            };

            Assert.True(CliCommandHandlers.RunAcceptanceWorkspaceMergeCore(context));
            Assert.Equal(0L, Assert.Single(verifier.ObservedBudgets));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public void FocusedVerification_DefaultWorkspacePassesZeroBudgetToBuildReceipt()
    {
        var root = CreateReducedAcceptanceCohortRepository();
        try
        {
            var registry = new OrchestratorProjectRegistry(Path.Combine(root, ".orchestrator", "test-registry"));
            var workspace = OrchestratorWorkspace.ForDirectory(root, root, OrchestratorWorkspace.DefaultTenantName, registry);
            Assert.Null(workspace.ProjectHomeDirectoryOrNull);
            var policy = ConductorAutonomyPolicy.Conservative with { TreeOutputStoreMaxBytes = 0 };
            File.WriteAllText(Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json"), policy.ToJson());
            var verifier = new BudgetRecordingVerifier(CreateIsolatedCleanupContext(root).Hooks.BuildStorageRoot!);

            var result = AcceptanceExecutionRunner.RunFocusedVerification(verifier, root, goalId: null,
                request: "focused", stableSlotIndex: null, stableSlotLease: null, runBaselineArm: false,
                TestContext.Current.CancellationToken, workspace.IntegrationBranch, workspace.OrchestratorDirectory,
                projectHomeDirectory: workspace.ProjectHomeDirectoryOrNull);

            Assert.True(result.Passed);
            Assert.Equal(0L, Assert.Single(verifier.ObservedBudgets));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private sealed class BudgetRecordingVerifier(DotnetBuildStorageRoot storageRoot) : IGoalAcceptanceVerifier
    {
        public List<long?> ObservedBudgets { get; } = [];

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner)
        {
            RecordBudget(executionOwner, worktreePath, goalId);
            return FakeAcceptanceVerifier.Passed().RunOwnedAsync(
                worktreePath, goalId, changedFiles, stableSlotIndex, stableSlotLease, executionOwner);
        }

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            RecordBudget(executionOwner, worktreePath, goalId);
            return Task.FromResult(new FocusedEvidenceRunResult(request, Accepted: true, Passed: true,
                Summary: "focused verification", Checks: []));
        }

        private void RecordBudget(object executionOwner, string worktreePath, GoalId? goalId)
        {
            var context = Assert.IsAssignableFrom<IAcceptanceRunExecutionContext>(executionOwner);
            ObservedBudgets.Add(BuildReceiptSite.Create(context, worktreePath, goalId?.Value, storageRoot).TreeOutputStoreMaxBytes);
        }
    }
}
