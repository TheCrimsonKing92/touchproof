using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Coordinates persisted gate waits without changing the conductor's hold decisions.
internal static class ConductorGateAttention
{
    internal static void Configure(ConductorDriver driver, OrchestratorWorkspace workspace,
        IGoalAcceptanceVerifier verifier, Func<Goal, PassedGateHold?> resolvePassedGateHold,
        OrchestratorProjectRegistry? registry = null)
    {
        driver.RepositoryAcceptanceGate = new(workspace, registry ?? OrchestratorProjectRegistry.CreateDefault(), verifier);
        driver.RepositoryTupleLanding = new(workspace, registry ?? OrchestratorProjectRegistry.CreateDefault());
        Configure(driver, workspace.OrchestratorDirectory, resolvePassedGateHold);
    }

    internal static void Configure(
        ConductorDriver driver, string orchestratorDirectory, Func<Goal, PassedGateHold?> resolvePassedGateHold)
    {
        var store = CollaborationItemStore.ForDirectory(orchestratorDirectory);
        driver.PassedGateHoldAttention = new(store, resolvePassedGateHold);
        driver.AwaitingVerificationGateAttention = new(store);
        driver.MultiRepositoryLandingHoldAttention = new(store, goal => driver.RepositoryTupleLanding?.Store.ReadFailure(goal.Id));
        driver.StalledEvidenceWaitAttention = new(store,
            goal => (driver._cohortKernel ?? driver._conductorTickKernel)?.GetPendingHumanInput(goal.Id));
        driver.PlannerBriefAmendmentHoldStalledAttention = new(store,
            () => driver._cohortKernel ?? driver._conductorTickKernel, driver._utcNow);
    }

    internal static void ReconcileAll(
        ConductorDriver driver, IEnumerable<Goal> goals, Action<string, Func<bool>> runPhase)
    {
        runPhase("reconcile-passed-gate-holds", () =>
        {
            driver.PassedGateHoldAttention?.ReconcileAll(goals);
            return true;
        });
        runPhase("reconcile-awaiting-verification-waits", () =>
        {
            driver.AwaitingVerificationGateAttention?.ReconcileAll(goals);
            return true;
        });
        runPhase("reconcile-planner-brief-amendment-hold-stalled", () =>
        {
            driver.PlannerBriefAmendmentHoldStalledAttention?.ReconcileAll(goals);
            return true;
        });
        runPhase("reconcile-stalled-evidence-waits", () =>
        {
            driver.StalledEvidenceWaitAttention?.ReconcileAll(goals);
            return true;
        });
        runPhase("reconcile-multi-repository-gate-waits", () =>
        {
            driver.MultiRepositoryLandingHoldAttention?.ReconcileAll(goals);
            return true;
        });
    }

    internal static void ReconcileOutcome(
        AgentOrchestratorKernel kernel, ConductorDriver driver, Goal goal, ConductorAdvanceOutcome outcome)
    {
        if (driver._cohortWorkspace is { } workspace)
            PassedGateHoldFaultIsolation.Run(goal, "reconcile-build-report-attention",
                () => OperatorInbox.ResolveAnsweredBuildReportEscalations(workspace, kernel.GetGoal(goal.Id), kernel.HumanInputRequests.ToArray()));
        PassedGateHoldFaultIsolation.Run(goal, "reconcile-outcome",
            () => driver.PassedGateHoldAttention?.Reconcile(kernel.GetGoal(goal.Id)));
        PassedGateHoldFaultIsolation.Run(goal, "reconcile-multi-repository-gate-outcome",
            () => driver.MultiRepositoryLandingHoldAttention?.Reconcile(kernel.GetGoal(goal.Id)));
        PassedGateHoldFaultIsolation.Run(goal, "reconcile-awaiting-verification-outcome",
            () => driver.AwaitingVerificationGateAttention?.Reconcile(kernel.GetGoal(goal.Id),
                outcome is ConductorAdvanceOutcome.Held { State: GoalLifecycleState.AwaitingVerification }));
        PassedGateHoldFaultIsolation.Run(goal, "reconcile-planner-brief-amendment-hold-stalled-outcome",
            () => driver.PlannerBriefAmendmentHoldStalledAttention?.Reconcile(kernel, goal.Id));
        PassedGateHoldFaultIsolation.Run(goal, "reconcile-stalled-evidence-wait-outcome",
            () => driver.StalledEvidenceWaitAttention?.Reconcile(kernel.GetGoal(goal.Id), kernel.GetPendingHumanInput(goal.Id)));
    }
}
