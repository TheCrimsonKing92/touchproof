using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorBatchLoop
{
    private readonly object _fairnessGate = new();
    private string? _fairnessHead;
    private int _consecutiveOvertakes;
    private string? _observedWaiter;
    private int _consecutiveObservedTicks;

    internal SoloRepairBypassSeniority BypassSeniority { get; init; } = new();

    internal ParallelAcceptanceOldestWaiterObservation ObserveOldestParallelAcceptanceWaiter(Goal? waiter)
    {
        lock (_fairnessGate)
        {
            if (waiter is null)
            {
                _observedWaiter = null;
                _consecutiveObservedTicks = 0;
            }
            else if (!string.Equals(_observedWaiter, waiter.Id.Value, StringComparison.Ordinal))
            {
                _observedWaiter = waiter.Id.Value;
                _consecutiveObservedTicks = 1;
            }
            else if (_consecutiveObservedTicks < int.MaxValue)
            {
                _consecutiveObservedTicks++;
            }

            return new(waiter, _consecutiveObservedTicks);
        }
    }

    internal bool ShouldDeferForParallelAcceptanceFairness(string oldestGoalId)
    {
        lock (_fairnessGate)
        {
            SelectFairnessHead(oldestGoalId);
            return _consecutiveOvertakes >= ParallelAcceptanceBoundedOvertakeLimit;
        }
    }

    private void RecordParallelAcceptanceFairnessGrant(string goalId, string? oldestGoalId)
    {
        if (string.IsNullOrWhiteSpace(oldestGoalId)) return;
        lock (_fairnessGate)
        {
            SelectFairnessHead(oldestGoalId);
            if (string.Equals(goalId, oldestGoalId, StringComparison.Ordinal))
                _consecutiveOvertakes = 0;
            else
                _consecutiveOvertakes++;
        }
    }

    private void SelectFairnessHead(string oldestGoalId)
    {
        if (string.Equals(_fairnessHead, oldestGoalId, StringComparison.Ordinal)) return;
        _fairnessHead = oldestGoalId;
        _consecutiveOvertakes = 0;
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

        lock (_fairnessGate)
        {
            if (oldestWaiter is not null && goal.Id != oldestWaiter.Id &&
                string.Equals(_fairnessHead, oldestWaiter.Id.Value, StringComparison.Ordinal) &&
                _consecutiveOvertakes >= ParallelAcceptanceBoundedOvertakeLimit)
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
        ParallelAcceptanceBatchState state, ConductorDriver driver,
        bool admissionSuppressed, int tick, List<string> progress)
    {
        if (BypassSeniority.GoalId is { } senior &&
            (admissionSuppressed || !state.OrderedEligible.Any(BypassSeniority.IsSenior)))
            BypassSeniority.ExpireIfDue(senior, tick, progress);

        return admissionSuppressed ? new(null, 0) : ConductorTickStepLedger.Measure("prep-oldest-waiter", () =>
            ObserveCurrentOldestWaiter(state, driver));
    }

    private ParallelAcceptanceOldestWaiterObservation ObserveCurrentOldestWaiter(
        ParallelAcceptanceBatchState state, ConductorDriver driver) =>
        ObserveOldestParallelAcceptanceWaiter(
            ParallelAcceptanceWaiterSelection.SelectForAdmission(state.OrderedEligible, state.LiveAttemptGoalIds, driver));

    private static void RecordParallelAcceptanceProgress(string line, List<string> changedGoalLines) =>
        changedGoalLines.Add(line);
}
