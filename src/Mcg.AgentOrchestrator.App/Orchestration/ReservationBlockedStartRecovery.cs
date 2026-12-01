using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ReservationBlockedStartRecovery
{
    internal const string DecisionStage = "dispatch-start-reservation-bound";

    internal static bool TryRederive(
        AgentOrchestratorKernel kernel, OrchestratorWorkspace? workspace, GoalId goalId, TaskId taskId,
        DateTimeOffset dispatchAt, string receiptId, DateTimeOffset now, int ticks)
    {
        if (workspace is null)
            return Apply(kernel);

        // Dispatch-start claims use the same goal transaction. On a conflict the repository
        // re-runs Apply on the newer snapshot before either the transition or event is saved.
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var result = repository.TransactGoalStateAsync<(GoalStateSnapshot? State, bool Recovered)>(
            DecisionStage, goalId, (state, _) =>
            {
                if (state is null)
                    return Task.FromResult((false, state, (state, false)));
                var current = AgentOrchestratorKernel.FromSnapshot(new OrchestratorSnapshot([state.Goal], state.HumanInputRequests));
                if (!Apply(current))
                    return Task.FromResult((false, (GoalStateSnapshot?)null, ((GoalStateSnapshot?)state, false)));
                var updated = state with { Goal = current.ExportGoalSnapshot(goalId) };
                return Task.FromResult((true, (GoalStateSnapshot?)updated, ((GoalStateSnapshot?)updated, true)));
            }).GetAwaiter().GetResult();
        if (result.State is not { } stored)
            return false;

        var addedEvents = result.Recovered
            ? GoalEventsTimelineMirror.AddedEntries(kernel.GetGoal(goalId).Timeline, stored.Goal.Timeline)
            : [];
        kernel.ReplaceGoalStateWithSnapshot(stored.Goal, stored.HumanInputRequests);
        if (result.Recovered)
            GoalEventsTimelineMirror.AppendMissing(
                new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory, kernel: kernel, integrationBranch: workspace.IntegrationBranch),
                goalId, addedEvents, DecisionStage);
        return result.Recovered;

        bool Apply(AgentOrchestratorKernel current)
        {
            if (!PreparedRetryReservation.TryRederive(current, goalId, taskId, dispatchAt, receiptId, now))
                return false;
            const string reason = "Re-derived a dispatch that remained unstarted past its retry reservation expiry.";
            current.RecordGoalPolicyDecision(goalId, reason,
                new ConductorTickOutcomePayload("Recovered", nameof(GoalLifecycleState.Dispatched), null,
                    new PolicyDecisionRecord(DecisionStage, "rederive", ticks, "expired-unstarted-reservation", reason,
                        [
                            new("goalId", goalId.Value),
                            new("taskId", taskId.Value),
                            new("receiptId", receiptId),
                            new("dispatchAt", dispatchAt.ToString("O", CultureInfo.InvariantCulture)),
                            new("tickCount", ticks.ToString(CultureInfo.InvariantCulture))
                        ])));
            return true;
        }
    }
}
