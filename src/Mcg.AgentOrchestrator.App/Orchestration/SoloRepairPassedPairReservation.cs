using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairPassedPairReservation(
    Func<ConductorDriver, Goal, GateReadyCandidateRevisionPair?>? readPassedPair = null,
    Func<ConductorDriver, MergeTrainAcceptanceStore?>? readStore = null)
{
    internal const string HoldReason = "SoloRepairPassedPairReservation";
    internal const string CandidateUnavailableReason = "reserved solo acceptance candidate unavailable; retry on next conduct tick";
    internal const int TickBound = ConductorBatchLoop.ParallelAcceptanceOldestWaiterStallTickThreshold;

    internal const int PassedPairReservationExpiryBound = 3;

    private MergeTrainAcceptanceStore? Store(ConductorDriver driver) =>
        readStore is null ? driver.MergeTrainReceiptStore : readStore(driver);

    internal static PassedPairReservationStreak? DecideRelease(Func<GoalId, PassedPairReservationStreak> read, GoalId goal) =>
        read(goal) is { Count: >= PassedPairReservationExpiryBound } streak ? streak : null;

    private readonly Dictionary<GoalId, GateReadyCandidateRevisionPair> _expiredPairs = new();
    private GateReadyCandidateRevisionPair? _pair;
    private bool _resumeOrdinaryAdmission;
    private readonly Queue<(GoalId Goal, GateReadyCandidateRevisionPair Pair)> _expiredSeats = new();
    internal SeatAttempt? CurrentSeat { get; private set; }

    internal SeatAttempt? BeginGroupedPass(ConductorDriver driver, bool enabled, int tick, List<string> progress)
    {
        return CurrentSeat = enabled && _expiredSeats.TryPeek(out var seat)
            ? new SeatAttempt(this, Store(driver)?.ReservationStreakWriter, seat.Goal, seat.Pair, tick, progress) : null;
    }

    internal sealed class SeatAttempt(SoloRepairPassedPairReservation owner, PassedPairReservationStreakTable? writer, GoalId reserved,
        GateReadyCandidateRevisionPair pair, int tick, List<string> progress)
    {
        private string? _filter;

        internal void Check(IEnumerable<Goal> goals, string filter)
        {
            if (_filter is null && !goals.Any(goal => goal.Id == reserved))
                _filter = filter;
        }

        internal void CheckCandidates(IEnumerable<ConductorSpeculativeAcceptanceCandidate> candidates, string filter)
        {
            if (_filter is null && !candidates.Any(candidate => candidate.GoalId == reserved))
                _filter = filter;
        }

        internal void Prepare(ref ConductorSpeculativeAcceptanceCandidate[] candidates, string? closure)
        {
            if (owner.GoalId is not null)
            {
                owner.CurrentSeat = null;
                return;
            }
            // Bypass seniority clears the entire candidate list before readiness can be checked.
            if (closure == "bypass-seniority")
                _filter ??= closure;
            var candidate = candidates.FirstOrDefault(item => item.GoalId == reserved);
            if (candidate?.ProjectionResult is not GateReadyCandidateProjectionResult.Ready ready)
                _filter ??= "candidate-not-ready";
            else if (pair != new GateReadyCandidateRevisionPair(ready.Projection.BranchRevision, ready.Projection.MainRevision))
                _filter ??= "pair-changed";
            if (_filter is not null)
            {
                Resolve(_filter);
                return;
            }
            // Capacity can reopen before selection. Only prioritize the bounded selector, keeping goal order intact.
            _filter = closure;
            candidates = candidates.OrderByDescending(item => item.GoalId == reserved).ToArray();
        }

        internal void ResolveClosed(bool open, bool suppressed) =>
            Resolve(suppressed ? "admission-suppressed" : open ? "acceptance-capacity" : _filter ?? "admission-suppressed");

        internal void Resolve(string? filter)
        {
            if (owner.CurrentSeat != this) return;
            if (filter is not null)
            {
                writer?.Increment(reserved, filter);
                RecordProgress(tick, progress, $"result=not-seated reserved={reserved.Value[..8]} filter={filter}");
            }
            owner._expiredSeats.Dequeue();
            owner.CurrentSeat = null;
        }

        internal void CheckSelection(ConductorMergeTrainSelection? selection,
            IReadOnlyList<ConductorSpeculativeAcceptanceCandidate> candidates, IReadOnlySet<string> suppressed,
            IReadOnlySet<string> ineligible, IReadOnlySet<string> implicated)
        {
            if (selection?.Members.Any(member => member.GoalId == reserved) == true) return;
            // Skip receipts are deduplicated across ticks. Replay the pure selector on the same inputs.
            string? skip = null;
            ConductorMergeTrainSelector.Select(candidates, suppressed, ineligible, implicated,
                (goal, reason) => { if (goal == reserved) skip = reason.ToString(); });
            Resolve(skip ?? "no-train-selection");
        }

        internal void CheckGuard(Goal[] eligible, ConductorSpeculativeAcceptanceCandidate[] candidates)
        {
            if (!eligible.Any(goal => goal.Id == reserved) || !candidates.Any(c => c.GoalId == reserved))
                Resolve("passed-receipt-member-guard");
            else if (eligible.Length < ConductorMergeTrainSelector.MinimumMembers)
                Resolve("minimum-members");
        }
    }

    internal static string? GroupedClosure(GoalId? held, bool bypass, Func<bool> suppressed,
        Goal? retry, bool capacity, bool enabled, Goal[] goals, Func<Goal, bool> circuitHold) =>
        held is not null ? "passed-pair-reservation" :
        bypass ? "bypass-seniority" :
        suppressed() ? "admission-suppressed" :
        retry is not null ? "transient-retry-priority" :
        !capacity ? "acceptance-capacity" :
        !enabled ? "merge-trains-disabled" :
        goals.Length < ConductorMergeTrainSelector.MinimumMembers ? "minimum-members" :
        goals.Any(circuitHold) ? "acceptance-engine-circuit" : null;

    internal ConductorMergeTrainSelection? SelectTrain(MergeTrainOldestWaiterPassBound bound,
        ConductorDriver driver, Goal[] eligible, ConductorSpeculativeAcceptanceCandidate[] candidates,
        IReadOnlySet<string> liveIds, Func<IReadOnlySet<string>> readIneligible, int tick, Action<string> progress)
    {
        CurrentSeat?.CheckGuard(eligible, candidates);
        if (eligible.Length < ConductorMergeTrainSelector.MinimumMembers) return null;
        var suppressed = driver.ReadSuppressedGroupedPairs();
        var ineligible = readIneligible();
        var implicated = driver.ReadTrainImplicatedMemberKeys();
        var selection = bound.Select(candidates, suppressed, ineligible, implicated, tick, progress);
        CurrentSeat?.CheckSelection(selection, candidates, suppressed, ineligible, implicated);
        if (selection is null || GoalSchedulingOrder.GroupKeepsHead(selection.Members.Select(member => member.GoalId.Value), eligible, liveIds))
            return selection;
        CurrentSeat?.Resolve("group-keeps-head");
        return null;
    }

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
        var store = Store(driver);
        List<(GoalId Goal, string Filter)> releases = [];
        ObserveAcquisition(driver, heldGoal, orderedEligible, evaluate is null ? null : CanAcquire, Record,
            store is null ? null : store.ReadReservationStreak, releases);
        foreach (var (goal, filter) in releases)
        {
            Record($"result=released reason=repeated-unseated reserved={goal.Value[..8]} filter={filter}");
            store!.ReservationStreakWriter!.MarkReported(goal);
        }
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

    internal void ObserveAcquisition(ConductorDriver driver, Goal? heldGoal, IReadOnlyList<Goal> orderedEligible,
        Func<Goal, GateReadyCandidateRevisionPair, bool>? canAcquire, Action<string> record,
        Func<GoalId, PassedPairReservationStreak>? read, List<(GoalId Goal, string Filter)> releases)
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
                ReadPassedPair(driver, goal, record) is not { } pair)
                continue;
            if (read is not null && DecideRelease(read, goal.Id) is { } streak)
            {
                if (!streak.Reported)
                    releases.Add((goal.Id, streak.Filter ?? throw new InvalidDataException("Missing reservation exclusion filter.")));
                continue;
            }
            if (_expiredPairs.GetValueOrDefault(goal.Id) == pair || !canAcquire(goal, pair))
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
        _expiredSeats.Enqueue((goal, _pair!));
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
                ? driver._soloBaselineRepair?.ReadCurrentPassedRetainedFindingPair(goal, subject => driver.ResolveCurrentAcceptanceHeads(subject).MainHeadSha)
                : readPassedPair(driver, goal);
        }
        catch (Exception ex)
        {
            record($"result=evidence-unavailable goal={goal.Id.Value[..8]} fault={ex.GetType().Name}");
            return null;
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

    internal void RecordTrainResult(ConductorDriver driver, ConductorMergeTrainSelection selection, ConductorMergeTrainRunResult run)
    {
        if (!run.GateStarted)
        {
            // Keep the queue head for the next tick. The second admission pass
            // sees the held members filtered out and cannot judge this attempt.
            CurrentSeat = null;
            return;
        }

        CurrentSeat?.Resolve(run.MemberResults.Count > 0 ? null : "train-run-no-members");
        if (Store(driver)?.ReservationStreakWriter is not { } writer) return;
        foreach (var member in selection.Members)
            if (run.MemberResults.ContainsKey(member.GoalId.Value))
                writer.Reset(member.GoalId);
    }

    internal void FinishTick(int tick, List<string> progress) => EndTick(text => RecordProgress(tick, progress, text));

    internal sealed class SoloAdmissionPass(SoloRepairPassedPairReservation reservation, ConductorDriver driver,
        GoalId? reservedGoal, int age, int width, int tick, List<string> progress)
    {
        private bool _turnUsed;

        internal bool IsReserved(Goal goal) => goal.Id == reservedGoal;

        internal IEnumerable<Goal> Order(IReadOnlyList<Goal> eligible) =>
            reservedGoal is null ? eligible : eligible.OrderByDescending(IsReserved);

        internal string? GetCompetitorHoldReason(Goal goal)
        {
            if (IsReserved(goal) || reservedGoal is not { } reserved ||
                (reservation.GoalId is null && !(_turnUsed && width == 1))) return null;

            var prefix = reserved.Value[..8];
            progress.Add($"ADMISSION tick={tick} result=held reason=solo-repair-passed-pair-reservation goal={goal.Id.Value[..8]} " +
                $"reserved={prefix} age={age}/{TickBound}");
            return $"{HoldReason} for {prefix}; retry on next conduct tick";
        }

        internal void RevalidateUnavailableCandidate(Goal goal, SoloAcceptanceAdmissionKind kind)
        {
            if (IsReserved(goal) && kind == SoloAcceptanceAdmissionKind.CandidateUnavailable)
                reservation.Revalidate(driver, goal, Record);
        }

        internal string? GetCandidateHoldReason(ConductorParallelAcceptanceCandidate candidate)
        {
            if (!IsReserved(candidate.Goal)) return null;
            if (!reservation.ValidateAdmissionPair(candidate, Record))
                return "reserved solo acceptance revision pair changed; retry on next conduct tick";
            return HasPendingTransientRetry(driver, candidate)
                ? "reserved solo acceptance waiting for transient retry; retry on next conduct tick"
                : null;
        }

        internal void ConsumeIfAdmitted(Goal goal, ConductorParallelAcceptanceAttemptDecision decision)
        {
            if (decision is
                { Kind: ConductorParallelAcceptanceAttemptDecisionKind.Running } or
                { Kind: ConductorParallelAcceptanceAttemptDecisionKind.Started, Attempt.Outcome: ConductorParallelAcceptanceAttemptOutcome.Running } or
                { Kind: ConductorParallelAcceptanceAttemptDecisionKind.Completed, Run.Acceptance: not null })
            {
                reservation.Store(driver)?.ReservationStreakWriter?.Reset(goal.Id);
                if (!IsReserved(goal)) return;
                _turnUsed = true;
                reservation.Consume(goal.Id, Record);
            }
        }

        private void Record(string text) => RecordProgress(tick, progress, text);
    }
}
