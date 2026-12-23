using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainDriftDispatchIntegration
{
    internal static void Configure(ConductorDriver driver, AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace,
        IReadOnlyList<AgentDefinition> agents, WorkerProfileCatalog profiles, Func<DateTimeOffset> utcNow,
        ProviderConnectionStatusAdapters? providerStatusAdapters = null)
    {
        driver.SelectMainDriftDispatchTaskIds = (goal, policy) => GoalDispatchOperations.PreviewSubscriptionStartTaskIds(
            kernel, workspace, goal, agents, profiles, policy.AllowsAutonomousHighRiskOwnership, utcNow(),
            ProviderAvailabilityResolver.ForWorkspace(workspace, profiles, utcNow, providerStatusAdapters));
        driver.ReadMainDriftObservation = goal => ObserveMainDrift(new MainDriftReceiptStore(workspace.OrchestratorDirectory),
            workspace.ExecutionDirectory, workspace.IntegrationBranch, goal.Id);
    }

    internal static (MainDriftReceipt? Receipt, string? MainRevision, string? GoalRevision) ObserveMainDrift(
        MainDriftReceiptStore store, string executionDirectory, string integrationBranch, GoalId goalId)
    {
        var receipt = store.Read(goalId);
        if (receipt is null) return default;

        var mainResolved = GitRefFileResolver.TryResolve(executionDirectory, $"refs/heads/{integrationBranch}", out var main);
        var goalResolved = GitRefFileResolver.TryResolve(executionDirectory, $"refs/heads/{GoalWorktrees.BranchName(goalId)}", out var head);
        return (receipt, mainResolved ? main : null, goalResolved ? head : null);
    }
}
