using Mcg.AgentOrchestrator.Core;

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

    internal void Observe(ConductorDriver driver, Goal? heldGoal, IReadOnlyList<Goal> orderedEligible,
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
        if (_pair == new GateReadyCandidateRevisionPair(candidate.BranchHeadSha, candidate.MainHeadSha)) return true;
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
                ? driver._soloBaselineRepair?.ReadCurrentPassedRetainedFindingPair(goal, driver.ReadSoloRepairReservationPair)
                : readPassedPair(driver, goal);
        }
        catch (Exception ex)
        {
            record($"result=evidence-unavailable goal={goal.Id.Value[..8]} fault={ex.GetType().Name}");
            return null;
        }
    }
}

internal sealed partial class ConductorDriver
{
    internal GateReadyCandidateRevisionPair ReadSoloRepairReservationPair(Goal goal)
    {
        var (candidate, main) = _resolveAcceptanceHeads(goal);
        return new(candidate, main);
    }
}
