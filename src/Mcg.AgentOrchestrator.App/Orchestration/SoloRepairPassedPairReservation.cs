using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairPassedPairReservation(
    Func<ConductorDriver, Goal, GateReadyCandidateRevisionPair?>? readPassedPair = null)
{
    internal const string HoldReason = "SoloRepairPassedPairReservation";
    internal const int TickBound = ConductorBatchLoop.ParallelAcceptanceOldestWaiterStallTickThreshold;

    private readonly Dictionary<GoalId, GateReadyCandidateRevisionPair> _expiredPairs = new();
    private GateReadyCandidateRevisionPair? _pair;
    private bool _resumeOrdinaryAdmission;

    internal GoalId? GoalId { get; private set; }
    internal int Age { get; private set; }

    internal Goal? FindHeldGoal(IReadOnlyList<Goal> eligible) =>
        GoalId is { } id ? eligible.FirstOrDefault(goal => goal.Id == id) : null;

    internal void ObserveBlockedTick(ConductorDriver driver, IReadOnlyList<Goal> eligible,
        int tick, List<string> progress) => Observe(driver, FindHeldGoal(eligible), [], null, tick, progress);

    internal void Observe(ConductorDriver driver, Goal? heldGoal, IReadOnlyList<Goal> orderedEligible,
        Func<Goal, SoloAcceptanceAdmission?>? evaluate, int tick, List<string> progress)
    {
        void Record(string text) => RecordProgress(tick, progress, text);
        Observe(driver, heldGoal, orderedEligible, evaluate is null ? null : CanAcquire, Record);
        if (evaluate is null) EndTick(Record);

        bool CanAcquire(Goal goal, GateReadyCandidateRevisionPair pair)
        {
            try
            {
                return evaluate!(goal) is { Kind: SoloAcceptanceAdmissionKind.Admissible, Candidate: { } candidate } &&
                    pair == ReadCandidatePair(candidate) && !HasPendingTransientRetry(driver, candidate);
            }
            catch (Exception ex)
            {
                Record($"result=eligibility-unavailable goal={goal.Id.Value[..8]} fault={ex.GetType().Name}");
                return false;
            }
        }
    }

    private void Observe(ConductorDriver driver, Goal? heldGoal, IReadOnlyList<Goal> orderedEligible,
        Func<Goal, GateReadyCandidateRevisionPair, bool>? canAcquire, Action<string> record)
    {
        if (_resumeOrdinaryAdmission)
        {
            _resumeOrdinaryAdmission = false;
            return;
        }

        Revalidate(driver, heldGoal, record);
        if (GoalId is not null)
        {
            Age++;
            return;
        }
        if (canAcquire is null) return;

        foreach (var goal in orderedEligible)
        {
            if (goal.Status != GoalStatus.Verified ||
                ReadPassedPair(driver, goal, record) is not { } pair ||
                _expiredPairs.GetValueOrDefault(goal.Id) == pair || !canAcquire(goal, pair))
                continue;

            GoalId = goal.Id;
            _pair = pair;
            Age = 1;
            return;
        }
    }

    internal void Revalidate(ConductorDriver driver, Goal? goal, Action<string> record)
    {
        if (GoalId is null) return;
        if (goal is not { Status: GoalStatus.Verified })
            Release("goal-no-longer-verified-eligible", record);
        else if (ReadPassedPair(driver, goal, record) != _pair)
            Release("evidence-not-current", record);
    }

    internal bool ValidateAdmissionPair(ConductorParallelAcceptanceCandidate candidate, Action<string> record)
    {
        if (_pair == ReadCandidatePair(candidate)) return true;
        Release("evidence-not-current", record);
        return false;
    }

    internal void Consume(GoalId goal, Action<string> record)
    {
        if (GoalId == goal) Release("admitted", record);
    }

    internal void EndTick(Action<string> record)
    {
        if (GoalId is not { } goal || Age < TickBound) return;
        _expiredPairs[goal] = _pair!;
        _resumeOrdinaryAdmission = true;
        Release("expired", record);
    }

    private void Release(string reason, Action<string> record)
    {
        record($"result=released reason={reason} reserved={GoalId!.Value[..8]} age={Age}");
        GoalId = null;
        _pair = null;
        Age = 0;
    }

    private GateReadyCandidateRevisionPair? ReadPassedPair(ConductorDriver driver, Goal goal, Action<string> record)
    {
        try
        {
            return readPassedPair is null
                ? driver._soloBaselineRepair?.ReadCurrentPassedRetainedFindingPair(goal, ReadCurrentPair)
                : readPassedPair(driver, goal);
        }
        catch (Exception ex)
        {
            record($"result=evidence-unavailable goal={goal.Id.Value[..8]} fault={ex.GetType().Name}");
            return null;
        }

        GateReadyCandidateRevisionPair ReadCurrentPair(Goal owner)
        {
            var (candidate, main) = driver.ResolveCurrentAcceptanceHeads(owner);
            return new(candidate, main);
        }
    }

    private static GateReadyCandidateRevisionPair ReadCandidatePair(ConductorParallelAcceptanceCandidate candidate) =>
        new(candidate.BranchHeadSha, candidate.MainHeadSha);

    private static bool HasPendingTransientRetry(ConductorDriver driver, ConductorParallelAcceptanceCandidate candidate) =>
        driver.ParallelAcceptanceAttemptCoordinator.CountPendingTransientRetries(candidate) is > 0 and < ParallelAcceptanceTransientFailureCap;

    private static void RecordProgress(int tick, List<string> progress, string text) =>
        progress.Add($"ADMISSION tick={tick} {text} reservation=solo-repair-passed-pair-reservation");

    internal SoloAdmissionPass BeginSoloAdmission(ConductorDriver driver, AgentOrchestratorKernel kernel, int width,
        int tick, List<string> progress)
    {
        if (GoalId is { } held)
            Revalidate(driver, kernel.GetGoal(held), text => RecordProgress(tick, progress, text));
        return new(this, driver, GoalId, Age, width, tick, progress);
    }

    internal void FinishTick(int tick, List<string> progress) => EndTick(text => RecordProgress(tick, progress, text));

    internal sealed class SoloAdmissionPass(SoloRepairPassedPairReservation reservation, ConductorDriver driver,
        GoalId? reservedGoal, int age, int width, int tick, List<string> progress)
    {
        private bool _turnUsed;

        internal bool IsReserved(Goal goal) => goal.Id == reservedGoal;

        internal IEnumerable<Goal> Order(IReadOnlyList<Goal> eligible) =>
            reservedGoal is null ? eligible : eligible.OrderByDescending(IsReserved);

        internal ParallelLandingOutcome? HoldCompetitor(Goal goal, ConductorAutonomyPolicy policy)
        {
            if (IsReserved(goal) || reservedGoal is not { } reserved ||
                (reservation.GoalId is null && !(_turnUsed && width == 1))) return null;

            var prefix = reserved.Value[..8];
            progress.Add($"ADMISSION tick={tick} result=held reason=solo-repair-passed-pair-reservation goal={goal.Id.Value[..8]} " +
                $"reserved={prefix} age={age}/{TickBound}");
            return Held(goal, policy, $"{HoldReason} for {prefix}; retry on next conduct tick");
        }

        internal void RevalidateUnavailableCandidate(Goal goal, SoloAcceptanceAdmissionKind kind)
        {
            if (IsReserved(goal) && kind == SoloAcceptanceAdmissionKind.CandidateUnavailable)
                reservation.Revalidate(driver, goal, Record);
        }

        internal ParallelLandingOutcome? HoldUnavailableCandidate(Goal goal, ConductorAutonomyPolicy policy) =>
            IsReserved(goal) ? Held(goal, policy, "reserved solo acceptance candidate unavailable; retry on next conduct tick") : null;

        internal ParallelLandingOutcome? HoldCandidate(ConductorParallelAcceptanceCandidate candidate, ConductorAutonomyPolicy policy)
        {
            if (!IsReserved(candidate.Goal)) return null;
            if (!reservation.ValidateAdmissionPair(candidate, Record))
                return Held(candidate.Goal, policy, "reserved solo acceptance revision pair changed; retry on next conduct tick");
            return HasPendingTransientRetry(driver, candidate)
                ? Held(candidate.Goal, policy, "reserved solo acceptance waiting for transient retry; retry on next conduct tick")
                : null;
        }

        internal void ConsumeIfAdmitted(Goal goal, ConductorParallelAcceptanceAttemptDecision decision)
        {
            if (IsReserved(goal) && decision is
                { Kind: ConductorParallelAcceptanceAttemptDecisionKind.Running } or
                { Kind: ConductorParallelAcceptanceAttemptDecisionKind.Started, Attempt.Outcome: ConductorParallelAcceptanceAttemptOutcome.Running } or
                { Kind: ConductorParallelAcceptanceAttemptDecisionKind.Completed, Run.Acceptance: not null })
            {
                _turnUsed = true;
                reservation.Consume(goal.Id, Record);
            }
        }

        private void Record(string text) => RecordProgress(tick, progress, text);

        private static ParallelLandingOutcome Held(Goal goal, ConductorAutonomyPolicy policy, string reason) =>
            new(ParallelAcceptanceHeld(goal, policy, reason, ConductorHoldOwner.AcceptanceQueue), null);
    }
}
