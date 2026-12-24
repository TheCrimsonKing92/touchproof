using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static partial class TerminalGoalSweep
{
    internal static (TerminalGoalSweepResult Sweep, ReconcileSweepRemediationOutcome Remediation) RunForConductor(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        TerminalGoalSweepCache cache,
        GoalWorktreeCleanupHooks cleanupHooks,
        ReconcileSweepRemediationCoordinator coordinator,
        bool admitRemedies,
        int buildRootReapIntervalSeconds,
        IReadOnlyDictionary<string, ConductorGoalReloadObservation> goalReloads,
        IReadOnlyDictionary<string, GoalStatus> evictedGoals,
        IReadOnlySet<string> checkpointHeldGoalIds,
        BackgroundDispatchRunner dispatchRunner,
        SweepReceiptDigestMetrics receiptDigests,
        bool inProcessColdFacts = false)
    {
        // Retained for the existing caller. Build-root admission depends on state changes.
        _ = buildRootReapIntervalSeconds;
        var storage = DotnetBuildEnvironmentManager.CaptureStorageRoot();
        ConductorTickStepLedger.Measure("acceptance-stream-cleanup", () =>
        {
            AcceptanceStreamCleanupLedger.ForStorage(storage).Sweep(TimeProvider.System.GetUtcNow());
            return true;
        });
        receiptDigests.CollectRefresh(() =>
        {
            var operations = new GoalDispatchOperations();
            foreach (var goal in kernel.Goals.ToArray())
            {
                try { ConductorTickStepLedger.Measure("refresh-dispatches", () => operations.RefreshDispatches(kernel, goal, dispatchRunner)); }
                catch { /* per-goal isolation */ }
            }
        });

        var buildRootGoals = ObserveConductorBuildRootGoals(
            kernel, goalReloads, evictedGoals, checkpointHeldGoalIds,
            GetOwnedRootSweepState(workspace.SqliteStatePath, storage).BuildRootTrigger);

        TerminalGoalSweepResult Sweep(SweepReceiptDigestMetrics? earlierDigests = null) =>
            ConductorTickStepLedger.Measure("terminal-sweep-run", () => Run(
                kernel, workspace.ExecutionDirectory, workspace.IntegrationBranch, cache: cache,
                cleanupHooks: cleanupHooks, dispatchRunner: dispatchRunner, workspace: workspace,
                reclaimGoalRoots: true, buildRootGoalObservation: buildRootGoals,
                receiptDigests: earlierDigests, inProcessColdFacts: inProcessColdFacts));

        var terminalSweep = Sweep(receiptDigests);
        var remediation = ConductorTickStepLedger.Measure("reconcile-remediation", () => coordinator.Process(terminalSweep, admitRemedies));
        if (remediation.RemedySucceeded)
            terminalSweep = Sweep().PreserveTerminalizationsFrom(terminalSweep);
        return (terminalSweep, remediation);
    }

    internal static (GoalId Id, GoalStatus Status)[] ObserveConductorBuildRootGoals(
        AgentOrchestratorKernel kernel,
        IReadOnlyDictionary<string, ConductorGoalReloadObservation> goalReloads,
        IReadOnlyDictionary<string, GoalStatus> evictedGoals,
        IReadOnlySet<string> checkpointHeldGoalIds,
        BuildRootChangeTrigger trigger)
    {
        // Checkpoint eviction leaves terminal metadata even when the next reload omits the goal.
        // Probe only ids the gate saw live. Current reload and aggregate observations take precedence.
        var checkpointedTerminals = trigger.SnapshotPreviouslyLiveGoals()
            .Select(id => (Id: id, Status: kernel.TryGetKnownDependencyGoalStatus(id, out var status) &&
                Enum.TryParse<GoalStatus>(status, out var parsedStatus) ? (GoalStatus?)parsedStatus : null))
            .Where(goal => goal.Status is { } status && IsTerminalSweepStatus(status))
            .Select(goal => (goal.Id, Status: goal.Status!.Value));

        return goalReloads.Where(pair => pair.Value is ConductorGoalReloadObservation.Terminal)
            .Select(pair => (Id: new GoalId(pair.Key), ((ConductorGoalReloadObservation.Terminal)pair.Value).Status))
            .Concat(ObserveBuildRootGoals(kernel, evictedGoals))
            .Concat(checkpointedTerminals)
            .Where(goal => !checkpointHeldGoalIds.Contains(goal.Id.Value))
            .ToArray();
    }

    private static IEnumerable<(GoalId Id, GoalStatus Status)> ObserveBuildRootGoals(
        AgentOrchestratorKernel kernel, IReadOnlyDictionary<string, GoalStatus>? evicted = null) =>
        (evicted?.Select(pair => (new GoalId(pair.Key), pair.Value)) ?? [])
        .Concat(kernel.Goals.Select(goal => (goal.Id, goal.Status)));
}
