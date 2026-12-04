using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairBypassSeniority(Func<Goal, string?, bool>? isRepairPending = null)
{
    private int _age;
    private int _lastTick;
    private GoalId? _repairPendingOldest;
    private readonly HashSet<GoalId> _deferredSoloReceiptReplays = [];

    internal GoalId? GoalId { get; private set; }
    internal bool BlocksGroupedAdmissionThisTick { get; private set; }

    internal void BeginTick(IReadOnlyList<Goal> eligible, int tick, List<string> progress)
    {
        // A Run starts its tick numbering over. Gaps within a Run still count toward the bound.
        var elapsed = tick > _lastTick ? tick - _lastTick : 1;
        _lastTick = tick;
        _repairPendingOldest = null;
        _deferredSoloReceiptReplays.Clear();
        BlocksGroupedAdmissionThisTick = false;
        if (GoalId is not { } senior) return;

        _age = (int)Math.Min((long)_age + elapsed, SoloRepairBypassSeniorityMaxTicks + 1);
        if (!eligible.Any(goal => goal.Id == senior && goal.Status == GoalStatus.Verified))
            Release("goal-no-longer-verified-eligible", tick, progress);
        else if (_age > SoloRepairBypassSeniorityMaxTicks)
            ExpireIfDue(senior, tick, progress);

        // Once reconciliation can defer receipts, grouped admission waits until the next tick.
        BlocksGroupedAdmissionThisTick = GoalId is not null;
    }

    internal bool IsSenior(Goal goal) => GoalId == goal.Id;

    internal IEnumerable<Goal> Prioritize(IEnumerable<Goal> ordered) =>
        GoalId is null ? ordered : ordered.OrderByDescending(IsSenior);

    internal bool IsRepairPendingHold(Goal goal, string? declineDetail) => goal.Status == GoalStatus.Verified &&
        (isRepairPending?.Invoke(goal, declineDetail) ?? declineDetail == SoloHoldReasons.RepairPending);

    internal string? CompetitorHold(Goal goal) => GoalId is { } senior && senior != goal.Id
        ? Describe(senior)
        : null;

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
