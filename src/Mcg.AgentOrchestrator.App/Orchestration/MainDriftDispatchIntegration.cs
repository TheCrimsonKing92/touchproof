using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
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
        ConfigureDeveloperRouting(driver, kernel, new MainDriftReceiptStore(workspace.OrchestratorDirectory),
            workspace.ExecutionDirectory, workspace.IntegrationBranch,
            new MainDriftBuildProof(workspace.ExecutionDirectory, workspace.ProjectHomeDirectoryOrNull, workspace.SqliteStatePath));
    }

    internal static void ConfigureDeveloperRouting(ConductorDriver driver, AgentOrchestratorKernel kernel, MainDriftReceiptStore store,
        string executionDirectory, string integrationBranch, MainDriftBuildProof proof) =>
        driver.ConfigureMainDriftBuildProof(proof,
            goal => ObserveMainDrift(store, executionDirectory, integrationBranch, goal.Id),
            (goalId, taskId, message, kind, cause, obligation) => kernel.RetryTaskAutomatically(goalId, taskId, message, cause,
                retryRoundKind: kind, authoritativeRetryFeedback: true, obligation: obligation));

    internal static string? HoldReason(Goal goal, ConductorAutonomyPolicy policy,
        Func<Goal, ConductorAutonomyPolicy, IReadOnlySet<TaskId>>? selectTaskIds,
        Func<Goal, (MainDriftReceipt? Receipt, string? MainRevision, string? GoalRevision)>? observe,
        Action<Goal, MainDriftReceipt>? route)
    {
        if (observe is null || selectTaskIds is null ||
            !goal.Tasks.Any(task => task.Status == WorkTaskStatus.Assigned && MainDriftDispatchGate.IsTargetRole(task.RequiredRole)))
            return null;

        var selected = selectTaskIds(goal, policy);
        var task = goal.Tasks.FirstOrDefault(task => selected.Contains(task.Id) && MainDriftDispatchGate.IsTargetRole(task.RequiredRole));
        if (task is null)
            return null;

        var (receipt, main, head) = observe(goal);
        var decision = MainDriftDispatchGate.Evaluate(receipt, main, head, task.RequiredRole);
        if (!decision.Hold)
            return null;

        if (receipt is not null && MainDriftDeveloperRoute.IsCurrent(receipt, goal.Id, main, head))
            route?.Invoke(goal, receipt);
        return decision.Reason;
    }

    internal static string ConflictMessage(string branch, IReadOnlyList<string> conflictPaths, AgentRole role,
        string integrationBranch) =>
        $"{role} dispatch blocked: {integrationBranch} conflicts with {branch} in {string.Join(", ", conflictPaths)}. " +
        "Conflict resolution requires semantic ownership and must be performed by the conductor or operator; " +
        "do not instruct a worker to rebase or resolve the branch integration.";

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
