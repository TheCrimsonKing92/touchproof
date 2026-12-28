using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Include measured entry points and their git launch helpers. Shared files can trigger multiple guards.
internal static class GuardClassCallPaths
{
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> LaunchBudget { get; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["MultiRepositoryLandingRepairLaunchBudgetTests"] =
            [
                "src/Mcg.AgentOrchestrator.App/Orchestration/MultiRepositoryLandingRepair.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/MultiRepositoryTupleLanding.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/MultiRepositoryAcceptanceGate.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/MultiRepositoryAcceptanceExecution.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/MultiRepositoryIntegrationBases.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/MultiRepositoryLandingFailedHold.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/GoalRepositoryCandidateIdentity.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/GoalRepositoryDispatchProvisioning.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/LandingExecutor.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalRepositoryCandidateTuples.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.CandidateIdentity.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/CandidateManifestIdentityMemo.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/MultiRepositoryLandingRecordStore.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/MultiRepositoryAcceptanceReceiptStore.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalRepositoryWorktreeProvisioner.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGateIntegrityNormalizer.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/GitRevisionReader.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/GoalRepositoryWorktreeLayout.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/GitCli.cs",
            ],
            ["HeavyFixtureGitLaunchReductionTests"] =
            [
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/HeavyFixtureGitLaunchBoundCheck.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/LaneSlotTimingReader.cs",
            ],
            ["MergeTrainWorkspaceGitLaunchBudgetTests"] =
            [
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.MergeTrains.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.AcceptanceCohorts.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.GitOps.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.SquashMessage.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/MainIntegrationSquash.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SourceSizeRatchetRetightener.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SourceSizeRatchet.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceWorkspaceIntegrityPreparer.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/CommitPairReadMemo.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/GitRefFileResolver.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/GitCli.cs",
            ],
            ["GoalWorktreeEnsureLaunchBudgetTests"] =
            [
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.Create.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktreeCreationProbe.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.GitOps.cs",
                "src/Mcg.AgentOrchestrator.Core/Application/GitRefStoreReader.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.Paths.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/GoalWorktreeLayout.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/GitRevisionReader.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/GitCli.cs",
            ],
            ["CliCommandTestsTerminalSweepColdFacts"] =
            [
                "src/Mcg.AgentOrchestrator.App/Orchestration/TerminalGoalSweep.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/TerminalGoalSweep.Conductor.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/TerminalGoalSweep.OwnedRoots.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/GoalGitColdFactReader.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/GoalGitFactIndex.cs",
                "src/Mcg.AgentOrchestrator.Core/Application/GitRefStoreReader.cs",
                "src/Mcg.AgentOrchestrator.Core/Application/GitScanConfigRelevance.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.Paths.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.Cleanup.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/GoalWorktreeLayout.cs",
                "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorTickStepLedger.cs",
                "src/Mcg.AgentOrchestrator.App/Cli/CliCommandHandlers.Goals.cs",
                "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.GitOps.cs",
                "src/Mcg.AgentOrchestrator.Execution/Processes/GitCli.cs",
            ],
        };

    internal static IReadOnlyList<string> HeavyFixtureGroup { get; } =
    [
        "src/Mcg.AgentOrchestrator.App/Orchestration/MergeTrainRedAttribution.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.AcceptanceCohortClassification.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/AcceptanceCohortVerificationClassifier.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/MergeTrainFocusedRecheckReceipt.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/MergeTrainFocusedRecheckReceiptAcceptance.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/MergeTrainMemberRecheck.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/MergeTrainGateReceiptExecution.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/LandingExecutor.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/LandingExecutor.MergeTrains.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/PullRequestLandingDelivery.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/PullRequestDeliveryTracker.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/TerminalGoalSweep.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/GoalGitFactIndex.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.AcceptanceCohorts.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.Cleanup.cs",
        "src/Mcg.AgentOrchestrator.Execution/Processes/GoalWorktreeLayout.cs",
        "src/Mcg.AgentOrchestrator.Execution/Processes/GitRevisionReader.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.MergeTrains.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.GitOps.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.Create.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.Paths.cs",
        "src/Mcg.AgentOrchestrator.Execution/Persistence/MergeTrainAcceptanceStore.cs",
        "src/Mcg.AgentOrchestrator.Execution/Processes/GitCli.cs",
    ];

    internal static HashSet<string> ChangedSources(IReadOnlyList<string> changedFiles)
    {
        var paths = changedFiles.Select(path => string.Join('/', path.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != ".")));
        return RepositoryChangeClassifier.Classify(paths).Files
            .Where(file => file.Categories.Contains(RepositoryChangeCategory.Source) && !file.IsGeneratedArtifact)
            .Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
