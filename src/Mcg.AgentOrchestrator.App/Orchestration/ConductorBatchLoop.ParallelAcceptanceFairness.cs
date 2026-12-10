using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorBatchLoop
{
    private static readonly object FairnessGate = new();
    private static string? s_fairnessHead;
    private static int s_consecutiveOvertakes;
    private static string? s_observedWaiter;
    private static int s_consecutiveObservedTicks;

    internal SoloRepairBypassSeniority BypassSeniority { get; init; } = new();

    internal static Goal? SelectOldestParallelAcceptanceWaiter(
        IReadOnlyList<Goal> orderedEligible,
        IReadOnlySet<string> liveAttemptGoalIds) =>
        orderedEligible.FirstOrDefault(goal => !liveAttemptGoalIds.Contains(goal.Id.Value));

    internal static ParallelAcceptanceOldestWaiterObservation ObserveOldestParallelAcceptanceWaiter(
        IReadOnlyList<Goal> orderedEligible,
        IReadOnlySet<string> liveAttemptGoalIds)
    {
        var waiter = SelectOldestParallelAcceptanceWaiter(orderedEligible, liveAttemptGoalIds);
        lock (FairnessGate)
        {
            if (waiter is null)
            {
                s_observedWaiter = null;
                s_consecutiveObservedTicks = 0;
            }
            else if (!string.Equals(s_observedWaiter, waiter.Id.Value, StringComparison.Ordinal))
            {
                s_observedWaiter = waiter.Id.Value;
                s_consecutiveObservedTicks = 1;
            }
            else if (s_consecutiveObservedTicks < int.MaxValue)
            {
                s_consecutiveObservedTicks++;
            }

            return new(waiter, s_consecutiveObservedTicks);
        }
    }

    internal static bool ShouldDeferForParallelAcceptanceFairness(string oldestGoalId)
    {
        lock (FairnessGate)
        {
            SelectFairnessHead(oldestGoalId);
            return s_consecutiveOvertakes >= ParallelAcceptanceBoundedOvertakeLimit;
        }
    }

    internal static void ResetParallelAcceptanceFairnessForTests()
    {
        lock (FairnessGate)
        {
            s_fairnessHead = null;
            s_consecutiveOvertakes = 0;
            s_observedWaiter = null;
            s_consecutiveObservedTicks = 0;
        }
    }

    private static void RecordParallelAcceptanceFairnessGrant(string goalId, string? oldestGoalId)
    {
        if (string.IsNullOrWhiteSpace(oldestGoalId)) return;
        lock (FairnessGate)
        {
            SelectFairnessHead(oldestGoalId);
            if (string.Equals(goalId, oldestGoalId, StringComparison.Ordinal))
                s_consecutiveOvertakes = 0;
            else
                s_consecutiveOvertakes++;
        }
    }

    private static void SelectFairnessHead(string oldestGoalId)
    {
        if (string.Equals(s_fairnessHead, oldestGoalId, StringComparison.Ordinal)) return;
        s_fairnessHead = oldestGoalId;
        s_consecutiveOvertakes = 0;
    }

    private void RecordParallelAcceptanceFairnessAdmission(
        Goal goal,
        Goal? oldestWaiter,
        ParallelAcceptanceOldestWaiterObservation? stalledOldestBypass,
        int tick,
        List<string> changedGoalLines, bool admitted)
    {
        if (admitted) BypassSeniority.RecordAdmission(goal.Id, stalledOldestBypass?.Waiter?.Id, tick, changedGoalLines);
        if (stalledOldestBypass is { Waiter: { } bypassed } bypass)
        {
            RecordParallelAcceptanceProgress(
                $"ADMISSION tick={tick} result=admitted reason=parallel-acceptance-stalled-oldest-bypass goal={goal.Id.Value[..8]} bypassedOldest={bypassed.Id.Value[..8]} stalledTicks={bypass.ConsecutiveTicks} threshold={ParallelAcceptanceOldestWaiterStallTickThreshold}",
                changedGoalLines);
            return;
        }

        lock (FairnessGate)
        {
            if (oldestWaiter is not null && goal.Id != oldestWaiter.Id &&
                string.Equals(s_fairnessHead, oldestWaiter.Id.Value, StringComparison.Ordinal) &&
                s_consecutiveOvertakes >= ParallelAcceptanceBoundedOvertakeLimit)
            {
                RecordParallelAcceptanceProgress(
                    $"ADMISSION tick={tick} result=cap-reached reason=parallel-acceptance-fairness goal={goal.Id.Value[..8]} oldest={oldestWaiter.Id.Value[..8]} limit={ParallelAcceptanceBoundedOvertakeLimit}",
                    changedGoalLines);
            }
        }
    }

    private bool ResolveBeforeSoloAdmission(ParallelAcceptanceBatchState state, SoloRepairPassedPairReservation.SoloAdmissionPass reservation,
        Goal goal, ConductorDriver driver, ConductorAutonomyPolicy policy, int tick, List<string> progress, HashSet<GoalId> changedGoalIds, bool drainAdmissionOnly)
    {
        if (state.Results.ContainsKey(goal.Id.Value) || (!drainAdmissionOnly && BypassSeniority.ResumeDeferredSoloReceiptReplay(goal, driver, policy,
            () => _acceptanceEngineCircuit?.Read(), state.Results, changedGoalIds, tick, progress, RecordParallelAcceptanceProgress))) return true;
        if (BypassSeniority.GoalId is not null || reservation.GetCompetitorHoldReason(goal) is not { } reason) return false;
        state.Results[goal.Id.Value] = new(ParallelAcceptanceHeld(goal, policy, reason, ConductorHoldOwner.AcceptanceQueue), null);
        return true;
    }

    private ParallelAcceptanceOldestWaiterObservation ObserveOldestWaiterForAdmission(
        ParallelAcceptanceBatchState state, bool admissionSuppressed, int tick, List<string> progress)
    {
        if (BypassSeniority.GoalId is { } senior &&
            (admissionSuppressed || !state.OrderedEligible.Any(BypassSeniority.IsSenior)))
            BypassSeniority.ExpireIfDue(senior, tick, progress);

        return admissionSuppressed ? new(null, 0) : ConductorTickStepLedger.Measure("prep-oldest-waiter", () =>
            ObserveOldestParallelAcceptanceWaiter(state.OrderedEligible, state.LiveAttemptGoalIds));
    }

    private static void RecordParallelAcceptanceProgress(string line, List<string> changedGoalLines) =>
        changedGoalLines.Add(line);
}
