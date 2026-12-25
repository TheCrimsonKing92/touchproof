using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorBatchLoop
{
    internal static ConductorAdvanceResult CohortMemberHeld(
        Goal goal, ConductorAutonomyPolicy policy, string detail) =>
        ParallelAcceptanceHeld(goal, policy,
            $"Acceptance cohort gate owns this member: {detail}", ConductorHoldOwner.BackgroundAttempt);

    internal static void TrackGoalOutcome(
        AgentOrchestratorKernel kernel, ConductorDriver driver, Goal goal, ConductorAdvanceOutcome outcome,
        DateTimeOffset observedAt, TimeSpan stallThreshold, HashSet<GoalId> changedGoalIds,
        List<string> tickLines,
        ConductEventLogWriter? conductEventLogWriter = null)
    {
        var wasStalled = goal.CurrentHold?.StalledAt is not null;
        ConductorGoalHoldTracker.TrackGoalOutcome(kernel, driver, goal, outcome, observedAt,
            stallThreshold, changedGoalIds, tickLines, conductEventLogWriter);
        if (wasStalled && goal.CurrentHold is null)
            OwnerlessStallDelivery.Recover(StallStore(driver), goal.Id.Value, line => EmitProgress(line, tickLines));
    }

    internal static readonly AsyncLocal<ICollaborationItemStore?> CurrentStallStore = new();

    private static ICollaborationItemStore? StallStore(ConductorDriver? driver) =>
        CurrentStallStore.Value ?? (driver?._cohortWorkspace is { } workspace
            ? CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory) : null);

    internal static void TrackGoalHold(
        AgentOrchestratorKernel kernel,
        Goal goal,
        string state,
        string blocker,
        DateTimeOffset observedAt,
        TimeSpan stallThreshold,
        HashSet<GoalId> changedGoalIds,
        List<string> tickLines,
        string? stableIdentity = null,
        ConductorDriver? driver = null,
        ConductEventLogWriter? conductEventLogWriter = null)
    {
        try
        {
            var observation = kernel.ObserveGoalHold(goal.Id, state, blocker, observedAt, stallThreshold, stableIdentity);
            if (observation.StateChanged)
            {
                changedGoalIds.Add(goal.Id);
            }

            var store = StallStore(driver);
            if (observation.Hold.StalledAt is null)
            {
                if (observation.StateChanged)
                    OwnerlessStallDelivery.Recover(store, goal.Id.Value, line => EmitProgress(line, tickLines));
                return;
            }
            if (!observation.BecameStalled && store is null)
                return;

            var repeatedForSeconds = Math.Max(
                0,
                (long)(observedAt - observation.Hold.StartedAt).TotalSeconds);
            if (observation.BecameStalled)
            {
                EmitProgress(
                    $"GOAL_STALLED goal={goal.Id.Value[..8]} state={Sanitize(state)} owner=none " +
                    $"repeatedForSeconds={repeatedForSeconds} blocker={FormatStalledBlockerDetail(blocker)}",
                    tickLines);
            }
            var channels = RaiseOwnerlessStallEscalation(goal, state, blocker, repeatedForSeconds,
                driver, conductEventLogWriter ?? CurrentConductEventLogWriter.Value);
            OwnerlessStallDelivery.DeliverStall(store, goal.Id.Value, observation.Hold, observedAt, channels,
                line => EmitProgress(line, tickLines));
        }
        catch (Exception ex)
        {
            // The watchdog is diagnostic safety infrastructure. A persistence or event-stream
            // failure here must not take down the conductor loop it is meant to protect.
            try
            {
                Console.Error.WriteLine(
                    $"GOAL_STALL_TRACKING_FAILED goal={goal.Id.Value[..8]} " +
                    $"exception={ex.GetType().Name} message={SanitizeHandoffDetail(ex.Message)}");
                Console.Error.Flush();
            }
            catch
            {
                // Console diagnostics are best effort during fault isolation.
            }
        }
    }

    private static (Action? Conduct, Action? Timeline) RaiseOwnerlessStallEscalation(
        Goal goal, string state, string blocker, long heldForSeconds,
        ConductorDriver? driver, ConductEventLogWriter? conduct)
    {
        var text = $"ownerless-hold-stalled state={Sanitize(state)} heldForSeconds={heldForSeconds} " +
            $"blocker={blocker.Replace('\r', ' ').Replace('\n', ' ')}";
        var lifecycleState = Enum.TryParse<GoalLifecycleState>(state, out var parsed)
            ? parsed : GoalLifecycleState.Blocked;
        var timeline = driver?.HoldEscalationEventWriter;
        return (conduct is null ? null : () => conduct.Append("goal-escalation", goal.Id.Value, text),
            timeline is null ? null : () => timeline.AppendGoalEscalated(
                goal.Id, lifecycleState, goal.Status, text, "ownerless-hold-stall"));
    }

    internal static void ClearGoalHold(
        AgentOrchestratorKernel kernel,
        Goal goal,
        HashSet<GoalId> changedGoalIds)
    {
        if (kernel.ClearGoalHold(goal.Id))
        {
            changedGoalIds.Add(goal.Id);
        }
    }
}
