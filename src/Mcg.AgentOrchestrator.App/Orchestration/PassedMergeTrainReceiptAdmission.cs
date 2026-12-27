using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static Mcg.AgentOrchestrator.App.Orchestration.PassedMergeTrainReceiptSelector;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Owns the pre-admission receipt pass; hold and stale-report state belong to the batch loop.
internal static class PassedMergeTrainReceiptAdmission
{
    internal delegate IReadOnlyList<(ConductorMergeTrainSelection Selection, MergeTrainReceipt Receipt)> FindReceipts(
        IReadOnlyList<ConductorSpeculativeAcceptanceCandidate> candidates,
        IReadOnlySet<string> ineligibleGoalIds,
        Action<MergeTrainReceipt, string> onStale,
        Action<MergeTrainReceipt, PassedMergeTrainReceiptHolds.Observation> onBlocked,
        IReadOnlyList<Goal> scopedGoals,
        IReadOnlySet<GoalId> observationGoalIds,
        Action<MergeTrainReceipt, Decline> onDeclined);

    internal static void DeclineWaiting(MergeTrainAcceptanceStore? store, PassedMergeTrainReceiptHolds holds,
        GoalId? senior, bool drainAdmissionOnly, int tick, List<string> changedGoalLines, Action<string, List<string>> recordProgress,
        IReadOnlyList<MergeTrainReceipt>? snapshot = null)
    {
        if (store is null) return;
        var decline = drainAdmissionOnly ? new Decline(DeclineReason.DrainAdmissionOnly, "drainAdmissionOnly=true") : senior switch
        {
            { } goal => new Decline(DeclineReason.SeniorityBlock, $"senior={goal.Value[..8]}"),
            _ => throw new InvalidOperationException("Missing train receipt admission block.")
        };
        foreach (var receipt in snapshot ?? ReadWaiting(store, tick, changedGoalLines, recordProgress))
            holds.RecordDecline(receipt, decline, tick, line => recordProgress(line, changedGoalLines));
    }

    private static IReadOnlyList<MergeTrainReceipt> ReadWaiting(MergeTrainAcceptanceStore store, int tick,
        List<string> changedGoalLines, Action<string, List<string>> recordProgress)
    {
        try
        {
            return ConductorTickStepLedger.Measure("prep-train-receipts", store.ReadWaitingPassedReceipts);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            recordProgress($"TRAIN_RECEIPT_READ_FAILED tick={tick} error={exception.GetType().Name} detail={exception.Message.ReplaceLineEndings(" ")}", changedGoalLines);
            return [];
        }
    }

    // The admission policy owns holds; the driver owns external observation and landing.
    internal sealed record Operations(
        FindReceipts Find,
        Func<Goal, ConductorAutonomyPolicy, GateReadyCandidateProjectionResult> Project,
        Func<ConductorMergeTrainSelection, Goal[], ConductorAutonomyPolicy, ConductorMergeTrainRunResult> Land,
        Func<MergeTrainReceipt, string, AcceptanceRevalidationPlan>? PlanRevalidation = null,
        Action<MergeTrainReceipt, AcceptanceRevalidationReceipt?>? RecordRevalidation = null,
        Func<string, IReadOnlyList<MergeTrainEjection>>? ReadAttemptEjections = null,
        Action<GoalId, string>? RecordDecision = null,
        Func<Goal, ConductorAutonomyPolicy, ConductorAdvanceResult?>? TryHoldRefusedCarry = null,
        MergeTrainAcceptanceStore? ReceiptStore = null);

    internal static (Goal[] Eligible, ConductorSpeculativeAcceptanceCandidate[] Candidates) Apply(
        ConductorDriver driver,
        ConductorAutonomyPolicy policy,
        Goal[] eligible,
        ConductorSpeculativeAcceptanceCandidate[] candidates,
        IReadOnlyList<Goal> scopedGoals,
        Dictionary<string, ParallelLandingOutcome> results,
        int tick,
        List<string> changedGoalLines,
        PassedMergeTrainReceiptHolds holds,
        HashSet<string> reportedStaleReceiptIds,
        Action<string> emitProgress,
        Action<string, List<string>> recordProgress,
        Func<Goal, string, ConductorAdvanceResult> heldResult, AgentOrchestratorKernel kernel,
        GoalId? senior = null, bool drainAdmissionOnly = false)
    {
        var operations = new Operations(
                (ready, ineligible, stale, blocked, scopedGoals, observed, declined) =>
                    driver.FindLandablePassedMergeTrainSelections(ready, ineligible, stale, blocked, scopedGoals, observed, onDeclined: declined),
                (goal, autonomy) => driver.ProjectGroupedAdmissionCandidate(goal, autonomy, kernel),
                (selection, goals, autonomy) => driver.RunMergeTrain(selection, goals, autonomy, landFromReceiptOnly: true),
                (receipt, currentMain) => AcceptanceRevalidationPlanner.Plan(driver.ExecutionDirectory,
                    receipt.Identity.ObservedMainRevision, currentMain,
                    receipt.Identity.Members.SelectMany(member => member.LandingPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
                (receipt, decision) => AcceptanceRevalidationReceipt.Record(driver.ExecutionDirectory, scopedGoals, receipt, decision),
                attemptId => MergeTrainAcceptanceStore.OpenReadOnly(Path.Combine(
                    OrchestratorWorkspace.ForDirectory(driver.ExecutionDirectory).OrchestratorDirectory,
                    "merge-train-acceptance.db")).ReadAttemptEjections(attemptId),
                (goalId, reason) => kernel.RecordGoalPolicyDecision(goalId, reason),
                (goal, autonomy) => driver.TryHoldRepeatSoloAcceptance(goal, autonomy, bindingOnly: true),
                driver.MergeTrainReceiptStore);
        return Apply(operations, policy, eligible, candidates, scopedGoals, results, tick, changedGoalLines, holds,
            reportedStaleReceiptIds, emitProgress, recordProgress, heldResult, senior, drainAdmissionOnly);
    }

    internal static (Goal[] Eligible, ConductorSpeculativeAcceptanceCandidate[] Candidates) Apply(
        Operations operations,
        ConductorAutonomyPolicy policy,
        Goal[] eligible,
        ConductorSpeculativeAcceptanceCandidate[] candidates,
        IReadOnlyList<Goal> scopedGoals,
        Dictionary<string, ParallelLandingOutcome> results,
        int tick,
        List<string> changedGoalLines,
        PassedMergeTrainReceiptHolds holds,
        HashSet<string> reportedStaleReceiptIds,
        Action<string> emitProgress,
        Action<string, List<string>> recordProgress,
        Func<Goal, string, ConductorAdvanceResult> heldResult,
        GoalId? senior = null, bool drainAdmissionOnly = false)
    {
        holds.DiscardPassDecisions();
        var waiting = operations.ReceiptStore is { } source
            ? ReadWaiting(source, tick, changedGoalLines, recordProgress) : [];
        if (drainAdmissionOnly)
        {
            holds.BeginDrainPass();
            DeclineWaiting(operations.ReceiptStore, holds, senior, true, tick, changedGoalLines, recordProgress, waiting);
            if (operations.ReceiptStore is { } draining)
                holds.Reconcile(draining, holds.PendingLandings.Active.ToArray(), reportedStaleReceiptIds,
                    line => recordProgress($"{line} tick={tick}", changedGoalLines), suppressed: true);
            return (eligible, candidates);
        }
        foreach (var expired in holds.BeginPass())
        {
            recordProgress($"PENDING_LANDING_HOLD_EXPIRED tick={tick} receipt={expired.ReceiptId} " +
                $"reason=hold-limit limitMinutes={PendingLandingHoldTransitions.HoldBudgetMinutes}", changedGoalLines);
        }
        var receiptObservationGoalIds = eligible.Select(goal => goal.Id)
            .Concat(holds.HeldGoalIds).ToHashSet();
        var ineligibleGoalIds = ConductorBatchLoop.TrainIneligibleCriterionEvidenceGoalIds(eligible);
        var heldMembers = new Dictionary<GoalId, MergeTrainReceipt>();
        var heldReceipts = new Dictionary<string, MergeTrainReceipt>(StringComparer.Ordinal);
        void Declined(MergeTrainReceipt receipt, Decline decline)
        {
            holds.RecordDecline(receipt, decline, tick, line => recordProgress(line, changedGoalLines));
        }

        void ReportStale(MergeTrainReceipt receipt, string moved)
        {
            holds.PendingLandings.InvalidateBinding(receipt);
            if (holds.ReportStaleOnce(reportedStaleReceiptIds, receipt))
            {
                if (!AcceptanceRevalidationReceipt.TryReport(receipt, moved, candidates, operations, tick, emitProgress))
                    emitProgress($"TRAIN_RECEIPT_STALE tick={tick} train={receipt.Identity.Value} " +
                        $"receipt={receipt.ReceiptId} moved={moved}");
            }
        }
        string Readiness(GoalId member)
        {
            var goal = scopedGoals.SingleOrDefault(goal => goal.Id == member);
            if (ineligibleGoalIds.Contains(member.Value) || (goal is not null &&
                ConductorBatchLoop.TrainIneligibleCriterionEvidenceGoalIds([goal]).Contains(member.Value)))
                return "ineligible-criterion-evidence";
            var projection = candidates.SingleOrDefault(candidate => candidate.GoalId == member)
                ?.ProjectionResult ?? (goal is null ? null : operations.Project(goal, policy));
            return (projection as GateReadyCandidateProjectionResult.Excluded)?.Reason.ToString()
                ?? GateReadyCandidateExclusionReason.GateNotReady.ToString();
        }

        foreach (var (selection, receipt) in operations.Find(
                     candidates, ineligibleGoalIds, ReportStale, (receipt, observation) =>
                     {
                         // Leave this receipt unobserved so the sweep drops any earlier hold on its peers.
                         var refused = observation.NotReadyGoalIds.FirstOrDefault(member =>
                             PassedAcceptanceReceiptReplay.HasRefusedCarryHold(member, results));
                         if (refused is not null)
                         {
                             Declined(receipt, new(DeclineReason.RefusedCarryHold, $"member={refused.Value[..8]}"));
                             return;
                         }

                         var landingHeldRequestIds = new Dictionary<GoalId, string>();
                         foreach (var member in observation.NotReadyGoalIds)
                         {
                             var goal = scopedGoals.SingleOrDefault(goal => goal.Id == member);
                             var projection = candidates.SingleOrDefault(candidate => candidate.GoalId == member)
                                 ?.ProjectionResult ?? (goal is null ? null : operations.Project(goal, policy));
                             if (projection is GateReadyCandidateProjectionResult.Excluded
                                 { Reason: GateReadyCandidateExclusionReason.LandingHeld, HoldRequestId: { } requestId })
                             {
                                 landingHeldRequestIds.Add(member, requestId);
                             }
                         }
                         var decision = holds.Observe(receipt,
                             observation with { LandingHeldRequestIds = landingHeldRequestIds }, operations.ReceiptStore);
                         if (decision.Released)
                             holds.PendingLandings.Release(receipt);
                         var unavailable = decision.BlockedMember ?? observation.NotReadyGoalIds.First();
                         var reason = Readiness(unavailable);
                         var missingMember = receipt.Identity.Members.FirstOrDefault(member =>
                             scopedGoals.All(goal => goal.Id != member.GoalId));
                         var disposition = decision.Moved switch
                         {
                             null when missingMember is not null => DeclineReason.MissingMember,
                             null => DeclineReason.MemberNotReady,
                             var moved when moved.StartsWith("member:", StringComparison.Ordinal) => DeclineReason.StaleMember,
                             _ => DeclineReason.StaleMain
                         };
                         Declined(receipt, new(disposition,
                             $"member={unavailable.Value[..8]} readiness={reason} moved={decision.Moved ?? "none"} " +
                             $"release={decision.ReleaseReason ?? (decision.Released ? "hold-limit" : "none")}"));
                         if (decision.Moved is not null)
                         {
                             ReportStale(receipt, decision.Moved);
                         }
                         else if (decision.Released && decision.ReleaseReason == "landing-held")
                         {
                             var member = decision.BlockedMember!.Value;
                             var request = decision.HoldRequestId!;
                             emitProgress($"TRAIN_RECEIPT_RELEASED train={receipt.Identity.Value} " +
                                 $"receipt={receipt.ReceiptId} reason=landing-held member={member[..Math.Min(8, member.Length)]} " +
                                 $"request={request[..Math.Min(8, request.Length)]}");
                         }
                         else if (decision.Released)
                         {
                             emitProgress($"TRAIN_RECEIPT_RELEASED train={receipt.Identity.Value} " +
                                 $"receipt={receipt.ReceiptId} reason=hold-limit");
                         }
                         else if (decision.BlockedMember is { } blocked)
                         {
                             holds.PendingLandings.ObserveExisting(receipt);
                             heldReceipts.TryAdd(receipt.ReceiptId, receipt);
                             recordProgress(
                                 $"TRAIN_RECEIPT_HELD tick={tick} train={receipt.Identity.Value} " +
                                 $"receipt={receipt.ReceiptId} member={blocked.Value[..8]} " +
                                 $"reason={reason} heldTicks={decision.HeldTicks}", changedGoalLines);
                             foreach (var member in decision.HeldGoalIds!)
                             {
                                 heldMembers.TryAdd(member, receipt);
                             }
                         }
                     }, scopedGoals, receiptObservationGoalIds, Declined))
        {
            var decided = selection.Members.FirstOrDefault(member => results.ContainsKey(member.GoalId.Value));
            if (decided is not null)
            {
                Declined(receipt, new(DeclineReason.MemberDecidedThisTick, $"member={decided.GoalId.Value[..8]}"));
                continue;
            }
            var run = operations.Land(selection, eligible, policy);
            var landedThisPass = run.LandingOutcome == GroupedLandingOutcome.Advanced ||
                run.LandingOutcome is null && run.Detail.StartsWith("outcome=passed", StringComparison.Ordinal);
            holds.RecordSilent(receipt, new(landedThisPass ? DeclineReason.Landed : DeclineReason.LandingNotCompleted,
                run.Detail.ReplaceLineEndings(" ")));
            if (run is { LandingOutcome: GroupedLandingOutcome.RetryableHold, Receipt: { } pending })
                holds.PendingLandings.Observe(pending);
            else
                holds.PendingLandings.Release(receipt);
            RecordMergeTrainResult(selection, eligible, policy, run, operations.TryHoldRefusedCarry,
                results, tick, changedGoalLines, recordProgress);
            if (run.Detail.StartsWith("outcome=passed", StringComparison.Ordinal))
            {
                ReportOmissions(operations, selection, receipt, tick, changedGoalLines, recordProgress);
                try { if (run.Receipt is { } landed) operations.RecordRevalidation?.Invoke(landed, null); }
                catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) { }
                // Landing moved main, so the observations made before it no longer justify a hold.
                heldMembers.Clear();
                heldReceipts.Clear();
                holds.PendingLandings.Clear();
                candidates = candidates
                    .Where(candidate => !results.ContainsKey(candidate.GoalId.Value))
                    .Select(candidate => new ConductorSpeculativeAcceptanceCandidate(
                        candidate.GoalId,
                        operations.Project(
                            eligible.Single(goal => goal.Id == candidate.GoalId), policy)))
                    .ToArray();
                break;
            }
        }
        holds.EndPass();
        foreach (var receipt in waiting)
        {
            if (holds.HasDecision(receipt)) continue;
            if (senior is not null)
            {
                Declined(receipt, new(DeclineReason.SeniorityBlock, $"senior={senior.Value[..8]}"));
                continue;
            }
            var missing = receipt.Identity.Members.FirstOrDefault(member => scopedGoals.All(goal => goal.Id != member.GoalId));
            var decided = receipt.Identity.Members.FirstOrDefault(member => results.ContainsKey(member.GoalId.Value));
            if (missing is not null)
                holds.RecordSilent(receipt, new(DeclineReason.MissingMember, $"member={missing.GoalId.Value[..8]}"));
            else if (decided is not null)
                holds.RecordSilent(receipt, new(DeclineReason.MemberDecidedThisTick, $"member={decided.GoalId.Value[..8]}"));
            else
                holds.RecordSilent(receipt, new(DeclineReason.NotSelected, "selection=none"));
        }
        var admissions = new List<string>();
        foreach (var goal in eligible.Where(goal => goal.Id != senior && heldMembers.ContainsKey(goal.Id) &&
                     !results.ContainsKey(goal.Id.Value)))
        {
            var receipt = heldMembers[goal.Id];
            var reason = $"reason={nameof(GateReadyCandidateExclusionReason.PassedTrainReceiptHeld)} " +
                $"train={receipt.Identity.Value} receipt={receipt.ReceiptId}";
            results[goal.Id.Value] = new ParallelLandingOutcome(
                heldResult(goal, reason), SlotIndex: null);
            admissions.Add($"ADMISSION tick={tick} result=held {reason} goal={goal.Id.Value[..8]}");
        }
        var activePendingLandings = holds.PendingLandings.Active.ToArray();
        if (operations.ReceiptStore is { } store)
            holds.Reconcile(store, activePendingLandings, reportedStaleReceiptIds,
                line => recordProgress($"{line} tick={tick}", changedGoalLines));
        else
            holds.DiscardPassDecisions();
        foreach (var consumed in holds.PendingLandings.ConsumeReservations(
                     PendingLandingAdmissionHold.Evaluate(
                         eligible.Where(goal => goal.Id != senior && !results.ContainsKey(goal.Id.Value)).ToArray(),
                         candidates, heldReceipts.Values.Concat(activePendingLandings),
                         goal => operations.Project(goal, policy)),
                     heldReceipts))
        {
            var decision = consumed.Proposal;
            var goal = eligible.Single(goal => goal.Id == decision.GoalId);
            results[goal.Id.Value] = new ParallelLandingOutcome(
                heldResult(goal, decision.Reason), SlotIndex: null);
            admissions.Add($"ADMISSION tick={tick} result=held reason=PendingLanding train={decision.Receipt.Identity.Value} " +
                $"receipt={decision.Receipt.ReceiptId} goal={goal.Id.Value[..8]}");
        }
        holds.PendingLandings.EndPass();
        foreach (var line in admissions)
            recordProgress(line, changedGoalLines);
        return ExcludeResults(eligible, candidates, results);
    }

    internal static (Goal[] Eligible, ConductorSpeculativeAcceptanceCandidate[] Candidates) ExcludeResults(
        Goal[] eligible, ConductorSpeculativeAcceptanceCandidate[] candidates,
        IReadOnlyDictionary<string, ParallelLandingOutcome> results) =>
        (eligible.Where(goal => !results.ContainsKey(goal.Id.Value)).ToArray(),
            candidates.Where(candidate => !results.ContainsKey(candidate.GoalId.Value)).ToArray());

    internal static void RecordMergeTrainResult(
        ConductorMergeTrainSelection selection, IReadOnlyList<Goal> eligible, ConductorAutonomyPolicy policy,
        ConductorMergeTrainRunResult run, Func<Goal, ConductorAutonomyPolicy, ConductorAdvanceResult?>? tryHold,
        Dictionary<string, ParallelLandingOutcome> results, int tick, List<string> changedGoalLines,
        Action<string, List<string>> recordProgress)
    {
        foreach (var member in run.MemberResults)
            results[member.Key] = new ParallelLandingOutcome(member.Value, SlotIndex: 0);
        recordProgress(
            $"ACCEPTANCE_TRAIN tick={tick} members={string.Join(',', selection.Members.Select(member => member.GoalId.Value[..8]))} " +
            $"ejected={string.Join(',', run.Ejections.Select(ejection => ejection.GoalId.Value[..8]))} {run.Detail}",
            changedGoalLines);

        if (tryHold is null) return;
        // Landing a passed receipt can discover a carry refusal after the initial admission check.
        // Revalidate members returned to admission before another receipt or gate can use them.
        foreach (var member in selection.Members)
        {
            if (results.ContainsKey(member.GoalId.Value)) continue;
            var goal = eligible.FirstOrDefault(candidate => candidate.Id == member.GoalId);
            if (goal is not null && tryHold(goal, policy) is { } hold)
                PassedAcceptanceReceiptReplay.RecordRepeatGateHold(hold, results, tick, changedGoalLines, recordProgress);
        }
    }

    private static void ReportOmissions(Operations operations, ConductorMergeTrainSelection selection,
        MergeTrainReceipt receipt, int tick, List<string> changedGoalLines,
        Action<string, List<string>> recordProgress)
    {
        IReadOnlyList<MergeTrainEjection> ejections = [];
        try
        {
            if ((receipt.Recheck?.TrainAttemptId ?? receipt.GateAttemptId) is { } attemptId)
                ejections = operations.ReadAttemptEjections?.Invoke(attemptId) ?? [];
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) { }
        var omissions = PassedMergeTrainReceiptSelector.Omissions(selection, receipt, ejections);
        if (omissions.Count == 0) return;
        recordProgress($"TRAIN_RECEIPT_PARTIAL tick={tick} train={receipt.Identity.Value} receipt={receipt.ReceiptId} " +
            $"landed={string.Join(',', selection.Members.Select(member => member.GoalId.Value[..8]))} " +
            $"omitted={string.Join(',', omissions.Select(omission => $"{omission.GoalId.Value[..8]}:{omission.Reason}"))}",
            changedGoalLines);
        foreach (var omission in omissions)
        {
            try
            {
                operations.RecordDecision?.Invoke(omission.GoalId,
                    $"merge train receipt {receipt.ReceiptId} landed without this goal: {omission.Reason}");
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException)) { }
        }
    }
}
