using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairBypassSeniority(Func<Goal, string?, bool>? isRepairPending = null,
    Func<Goal, bool>? hasLiveRechecks = null)
{
    private int _age;
    private int _lastTick;
    private GoalId? _repairPendingOldest;
    private readonly HashSet<GoalId> _deferredSoloReceiptReplays = [];
    private GoalId? _reservationWaiter;
    private GoalPriority? _reservedPriority;
    private int _reservationAge;
    private bool _reservationConfirmedThisTick;

    internal GoalId? GoalId { get; private set; }
    internal GoalId? BlockingSeniorThisTick { get; private set; }
    internal bool BlocksGroupedAdmissionThisTick => BlockingSeniorThisTick is not null;

    internal void BeginTick(IReadOnlyList<Goal> eligible, int tick, List<string> progress)
    {
        // A Run starts its tick numbering over. Gaps within a Run still count toward the bound.
        var elapsed = tick > _lastTick ? tick - _lastTick : 1;
        _lastTick = tick;
        _repairPendingOldest = null;
        _deferredSoloReceiptReplays.Clear();
        BlockingSeniorThisTick = null;
        _reservationConfirmedThisTick = false;
        if (_reservationWaiter is { } waiter)
        {
            _reservationAge = (int)Math.Min((long)_reservationAge + elapsed, SoloRepairBypassSeniorityMaxTicks);
            if (!eligible.Any(goal => goal.Id == waiter && goal.Status == GoalStatus.Verified &&
                GoalEffectivePriorityIndex.EffectiveLevel(goal) >= GoalPriority.High))
                ReleaseReservation("waiter-ineligible", tick, progress.Add);
            else if (_reservationAge >= SoloRepairBypassSeniorityMaxTicks && _reservedPriority is not null)
            {
                progress.Add($"ADMISSION tick={tick} result=expired reason=solo-baseline-repair-reservation-expired {DescribeReservation(waiter)}");
                _reservedPriority = null;
            }
        }
        if (GoalId is not { } senior) return;

        _age = (int)Math.Min((long)_age + elapsed, SoloRepairBypassSeniorityMaxTicks + 1);
        if (!eligible.Any(goal => goal.Id == senior && goal.Status == GoalStatus.Verified))
            Release("goal-no-longer-verified-eligible", tick, progress);
        else if (_age > SoloRepairBypassSeniorityMaxTicks)
            ExpireIfDue(senior, tick, progress);

        // Once reconciliation can defer receipts, grouped admission waits until the next tick.
        BlockingSeniorThisTick = GoalId;
    }

    internal bool IsSenior(Goal goal) => GoalId == goal.Id;

    internal IEnumerable<Goal> Prioritize(IEnumerable<Goal> ordered) =>
        GoalId is null ? ordered : ordered.OrderByDescending(IsSenior);

    internal bool IsRepairPendingHold(Goal goal, string? declineDetail) => goal.Status == GoalStatus.Verified &&
        (isRepairPending?.Invoke(goal, declineDetail) ?? declineDetail == SoloHoldReasons.RepairPending);

    internal string? CompetitorHold(Goal goal) => GoalId is { } senior && senior != goal.Id
        ? Describe(senior)
        : null;

    internal SoloAcceptanceAdmission ApplyReservation(SoloAcceptanceAdmission admission, Goal goal, ConductorDriver driver,
        Goal? firstWaiter, bool hasLiveAttempt, int tick, Action<string>? emit)
    {
        if (emit is null) return admission;
        if (_reservationWaiter is { } priorWaiter && priorWaiter != firstWaiter?.Id)
            ReleaseReservation("waiter-ineligible", tick, emit);
        if (goal.Id == firstWaiter?.Id)
            ObserveReservationWaiter(goal, driver, admission.OldestRepairPending, admission.Candidate is not null, tick, emit);

        if (admission.Kind == SoloAcceptanceAdmissionKind.Admissible && !hasLiveAttempt && _reservationConfirmedThisTick &&
            _reservationWaiter is { } waiter && waiter != goal.Id && _reservedPriority is { } priority &&
            GoalEffectivePriorityIndex.EffectiveLevel(goal) < priority)
        {
            var hold = DescribeReservation(waiter);
            return new(SoloAcceptanceAdmissionKind.RepairReservation,
                Reason: $"solo baseline repair reservation waiting for {hold}",
                ProgressLine: $"ADMISSION tick={tick} result=held reason=solo-baseline-repair-reservation-held goal={goal.Id.Value[..8]} {hold}");
        }

        return admission;
    }

    private void ObserveReservationWaiter(Goal waiter, ConductorDriver driver, bool repairPending,
        bool candidateBuilt, int tick, Action<string> emit)
    {
        var priority = GoalEffectivePriorityIndex.EffectiveLevel(waiter);
        if (priority < GoalPriority.High)
            ReleaseReservation("waiter-ineligible", tick, emit);
        else if (!repairPending)
        {
            // A temporary admission hold cannot prove that an expired repair episode ended.
            if (candidateBuilt || _reservedPriority is not null)
                ReleaseReservation(candidateBuilt ? "rechecks-finished" : "waiter-ineligible", tick, emit);
        }
        else if (!HasLiveRechecks(waiter, driver))
            ReleaseReservation("rechecks-not-in-flight", tick, emit);
        else if (GoalId is not null)
        {
            if (_reservedPriority is not null)
                ReleaseReservation("waiter-ineligible", tick, emit);
        }
        else if (_reservationWaiter is null)
        {
            _reservationWaiter = waiter.Id;
            _reservationAge = 0;
            _reservedPriority = priority;
            _reservationConfirmedThisTick = true;
        }
        else if (_reservedPriority is not null)
        {
            _reservedPriority = priority;
            _reservationConfirmedThisTick = true;
        }
    }

    private bool HasLiveRechecks(Goal waiter, ConductorDriver driver) =>
        hasLiveRechecks?.Invoke(waiter) ?? driver._soloBaselineRepair?.HasLiveRechecks(waiter) ?? false;

    private string DescribeReservation(GoalId waiter) =>
        $"reserved={waiter.Value[..8]} age={_reservationAge}/{SoloRepairBypassSeniorityMaxTicks}";

    private void ReleaseReservation(string cause, int tick, Action<string> emit)
    {
        if (_reservationWaiter is { } waiter && _reservedPriority is not null)
            emit($"ADMISSION tick={tick} result=released reason=solo-baseline-repair-reservation-released cause={cause} {DescribeReservation(waiter)}");
        _reservationWaiter = null;
        _reservedPriority = null;
        _reservationConfirmedThisTick = false;
    }

    internal void RecordRepairPendingOldest(GoalId goal) => _repairPendingOldest = goal;

    internal void ReplayPassedSoloReceipt(Goal goal, ConductorDriver driver, ConductorAutonomyPolicy policy,
        Func<AcceptanceEngineHealthSnapshot?> readHealth, Dictionary<string, ParallelLandingOutcome> results,
        HashSet<GoalId> changedGoalIds, int tick, List<string> progress, Action<string, List<string>> recordProgress)
    {
        driver._soloBaselineRepair?.UseBypassSeniority(this);
        if (GoalId is { } senior && senior != goal.Id)
        {
            _deferredSoloReceiptReplays.Add(goal.Id);
            return;
        }

        PassedAcceptanceReceiptReplay.TryBeforeAdmission(0, goal, driver, policy, readHealth, results,
            changedGoalIds, tick, progress, recordProgress);
        if (IsSenior(goal) && results.GetValueOrDefault(goal.Id.Value)?.Result.Outcome is
            ConductorAdvanceOutcome.Executed { Description: var description } &&
            description.StartsWith("Landed:", StringComparison.Ordinal))
        {
            Release("admitted", tick, progress);
        }
    }

    internal bool ResumeDeferredSoloReceiptReplay(Goal goal, ConductorDriver driver, ConductorAutonomyPolicy policy,
        Func<AcceptanceEngineHealthSnapshot?> readHealth, Dictionary<string, ParallelLandingOutcome> results,
        HashSet<GoalId> changedGoalIds, int tick, List<string> progress, Action<string, List<string>> recordProgress)
    {
        // An expiry or admission can end protection after reconciliation. Honor the same receipt
        // and operator checks before this goal can start new gate work in the current tick.
        if (GoalId is not null || !_deferredSoloReceiptReplays.Remove(goal.Id)) return false;

        ReplayPassedSoloReceipt(goal, driver, policy, readHealth, results, changedGoalIds, tick, progress, recordProgress);
        return results.ContainsKey(goal.Id.Value);
    }

    internal void RecordAdmission(GoalId goal, GoalId? bypassedOldest, int tick, List<string> progress)
    {
        if (_reservationWaiter == goal)
            ReleaseReservation("admitted", tick, progress.Add);
        if (GoalId == goal)
            Release("admitted", tick, progress);
        if (GoalId is null && bypassedOldest is { } bypassed && bypassed == _repairPendingOldest)
        {
            GoalId = bypassed;
            _age = 0;
        }
    }

    internal void ExpireIfDue(GoalId? goal, int tick, List<string> progress)
    {
        if (_age >= SoloRepairBypassSeniorityMaxTicks && GoalId is { } senior && senior == goal)
            End("result=expired reason=solo-baseline-repair-seniority-expired", tick, progress);
    }

    private string Describe(GoalId senior) =>
        $"senior={senior.Value[..8]} age={_age}/{SoloRepairBypassSeniorityMaxTicks}";

    private void Release(string cause, int tick, List<string> progress) =>
        End($"result=released reason=solo-baseline-repair-seniority-released cause={cause}", tick, progress);

    private void End(string detail, int tick, List<string> progress)
    {
        progress.Add($"ADMISSION tick={tick} {detail} {Describe(GoalId!)}");
        GoalId = null;
    }
}

internal static class SoloAcceptanceCandidatePreparation
{
    internal static ConductorParallelAcceptanceCandidate? TryBuild(ConductorDriver driver, Goal goal,
        ConductorAutonomyPolicy policy, int slotIndex, out Exception? exception, out string? declineReason)
    {
        exception = null;
        declineReason = null;
        try
        {
            return driver.TryBuildParallelAcceptanceCandidate(goal, policy, slotIndex, out declineReason);
        }
        catch (Exception ex)
        {
            exception = ex;
            return null;
        }
    }

    internal static string FormatUnavailable(Exception exception) =>
        exception is ConductorDriver.EvidenceMutationLeaseUnavailableException
            ? exception.Message
            : $"parallel acceptance candidate unavailable; retry on next conduct tick: {SanitizeReason(exception.Message)}";
}
