using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Owns application of reconciled passes; receipt custody and current-goal checks remain in the driver.
internal static class PassedAcceptanceReceiptReplay
{
    internal static ConductorParallelAcceptanceCandidate ReadAcceptanceCandidate(Goal goal,
        Func<Goal, (string? BranchHeadSha, string? MainHeadSha)> resolveHeads,
        Func<Goal, IReadOnlyList<string>> getLandingFileScopes)
    {
        var heads = resolveHeads(goal);
        return ConductorParallelAcceptanceCandidate.Create(goal, 0, getLandingFileScopes(goal),
            heads.BranchHeadSha, heads.MainHeadSha);
    }

    internal static ConductorAdvanceResult? TryHoldRepeatSoloAcceptance(
        Goal goal, ConductorAutonomyPolicy policy, AcceptanceEngineHealthSnapshot? health,
        ConductorParallelAcceptanceAttemptCoordinator coordinator,
        Func<Goal, (string? BranchHeadSha, string? MainHeadSha)> resolveHeads,
        Func<Goal, ConductorParallelAcceptanceCandidate> readCandidate,
        Func<Goal, string, IDisposable?> tryAcquireMutationLease,
        Func<Goal, ConductorAdvanceResult> leaseHeld,
        string? executionDirectory, bool isConductorTick, bool bindingOnly,
        AgentOrchestratorKernel? kernel, string? orchestratorDirectory, ISet<GoalId>? changedGoalIds)
    {
        if (goal.Status is not (GoalStatus.Verified or GoalStatus.Verifying) ||
            MultiRepositoryGoal.Applies(goal) ||
            policy.GetTransitionDecision(GoalLifecycleState.Verified) == ConductorTransitionDecision.Escalate ||
            ConductorBatchLoop.IsAcceptanceEngineCircuitHoldRequired(goal.Status, health))
            return null;

        if (AcceptanceCriterionEvidence.StaleFullGateBindings(goal, null).Length > 0)
        {
            var heads = resolveHeads(goal);
            if (AcceptanceCriterionEvidence.StaleFullGateBindings(goal, heads.BranchHeadSha).Length > 0 &&
                coordinator.GetUnreconciledAttempts([goal.Id.Value]).Count == 0 &&
                coordinator.EvaluateRefusedCarryAdmission(
                    goal, heads.BranchHeadSha, heads.MainHeadSha, policy, executionDirectory) is { } bindingHold)
                return bindingHold;
        }

        if (bindingOnly || AcceptanceCriterionEvidence.OperatorPreLandingBlockers(goal, null).Length == 0 ||
            !coordinator.HasPassedReconciledReceipt(goal.Id.Value) ||
            coordinator.GetUnreconciledAttempts([goal.Id.Value]).Count != 0)
            return null;

        // Record the decision only while holding the same goal mutation custody as replay.
        using var mutation = tryAcquireMutationLease(goal, GoalOperationJournal.RepeatGateDeferralOperation);
        if (mutation is null)
        {
            var result = leaseHeld(goal);
            var held = (ConductorAdvanceOutcome.Held)result.Outcome;
            var decision = VerifyingStagePolicy.Evaluate(new(GoalLifecycleState.Verified, isConductorTick,
                goal.Status, ReplacementLeaseAvailable: false, ReplacementLeaseReason: held.Reason));
            return result with { Outcome = held with { Decision = decision.ToRecord() } };
        }
        var candidate = readCandidate(goal);
        if (string.IsNullOrWhiteSpace(candidate.BranchHeadSha)) return null;
        goal = candidate.Goal;
        var blockers = AcceptanceCriterionEvidence.OperatorPreLandingBlockers(goal, candidate.BranchHeadSha);
        if (blockers.Length == 0) return null;
        var pass = coordinator.ReadHistoricalFullPass(candidate);
        if (pass is null) return null;

        // Drain can reconcile a pass before landing completion records deferred evidence.
        if (kernel is not null)
        {
            DeferredOperatorVerdictRecorder.Record(goal, kernel, candidate.BranchHeadSha, pass.AttemptId, orchestratorDirectory);
            var remainingBlockers = AcceptanceCriterionEvidence.OperatorPreLandingBlockers(goal, candidate.BranchHeadSha);
            if (changedGoalIds is not null && !blockers.SequenceEqual(remainingBlockers))
                changedGoalIds.Add(goal.Id);
            blockers = remainingBlockers;
            if (blockers.Length == 0) return null;
        }

        var directory = executionDirectory ??
            throw new InvalidOperationException("Repeat gate deferral requires a durable execution directory.");
        GoalOperationJournal.RepeatGateDeferred(directory, goal, pass, blockers);
        return new ConductorAdvanceResult(goal.Id.Value, candidate.GoalPrefix, policy.Name,
            AcceptanceCriterionEvidence.CreateRepeatGateHold(goal, candidate.BranchHeadSha, pass, blockers));
    }

    internal static ConductorAdvanceResult? LandingHold(Goal goal, ConductorAutonomyPolicy policy,
        Func<ConductorAdvanceResult?> ownerHold, Func<bool> apparatusHold,
        Func<string?, string?, string> formatCandidate)
    {
        if (ownerHold() is { } ownerResult) return ownerResult;
        if (!apparatusHold()) return null;
        var failure = goal.LatestAcceptanceFailure!;
        var decision = VerifiedAdmissionPolicy.Evaluate(new VerifiedAdmissionFacts(goal.Status)
        {
            ApparatusHold = true, ApparatusBranchSha = failure.BranchHeadSha ?? "unknown",
            ApparatusMainSha = failure.MainHeadSha ?? "unknown",
            ApparatusCandidate = formatCandidate(failure.BranchHeadSha, failure.MainHeadSha)
        });
        return new ConductorAdvanceResult(goal.Id.Value, goal.Id.Value[..8], policy.Name,
            new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, decision.Reason,
                StableIdentity: decision.StableIdentity.Length == 0 ? null : decision.StableIdentity)
            { Decision = decision.ToRecord() });
    }

    internal sealed record LandingOperations(
        Func<ConductorParallelAcceptanceCandidate, ConductorAdvanceResult?> Rebase,
        Func<(string? BranchHeadSha, string? MainHeadSha)> ResolveHeads,
        Func<ConductorParallelAcceptanceCandidate, AcceptanceVerificationSummary, AcceptanceMainAdvanceDisposition> Carry,
        Func<ConductorParallelAcceptanceCandidate, AcceptanceVerificationSummary, ConductorAdvanceResult> Land,
        Action<ConductorParallelAcceptanceAttempt, string?> RecordLanding,
        Func<ConductorParallelAcceptanceAttempt, bool> WasRepeatGateDeferred);

    internal static ConductorAdvanceResult? Apply(
        ConductorParallelAcceptanceAttemptDecision decision,
        LandingOperations operations)
    {
        var run = decision.Run!;
        var original = run.Candidate;
        var acceptance = run.Acceptance!;
        var rebase = operations.Rebase(original);
        if (rebase is not null)
            return rebase;
        var current = operations.ResolveHeads();
        if (original.BranchHeadSha != current.BranchHeadSha || original.MainHeadSha != current.MainHeadSha)
        {
            // Only an actual deferral owns the historical pass. Satisfied Operator
            // prerequisites outside that path retain normal carry classification.
            if (!string.Equals(original.MainHeadSha, current.MainHeadSha, StringComparison.OrdinalIgnoreCase) &&
                operations.WasRepeatGateDeferred(decision.Attempt))
                return null;
            var disposition = operations.Carry(original, acceptance);
            if (disposition is not (AcceptanceMainAdvanceDisposition.Unchanged or AcceptanceMainAdvanceDisposition.Disjoint))
                return null; // Fresh validation still goes through ordinary capacity admission.
        }
        var result = operations.Land(original, acceptance);
        if (result.Outcome is ConductorAdvanceOutcome.Executed { Description: var message } &&
            message.StartsWith("Landed:", StringComparison.Ordinal))
            operations.RecordLanding(decision.Attempt, current.MainHeadSha);
        return result;
    }

    internal static bool TryBeforeAdmission(
        int unreconciledAttemptCount,
        Goal goal,
        ConductorDriver driver,
        ConductorAutonomyPolicy policy,
        Func<AcceptanceEngineHealthSnapshot?> readHealth,
        Dictionary<string, ParallelLandingOutcome> results,
        HashSet<GoalId> changedGoalIds,
        int tick,
        List<string> changedGoalLines,
        Action<string, List<string>> recordProgress)
    {
        if (unreconciledAttemptCount != 0)
            return false;
        var health = readHealth();
        var circuitHold = CircuitHold(goal, policy, health);
        if (circuitHold is not null)
        {
            results[goal.Id.Value] = new ParallelLandingOutcome(circuitHold, null);
            recordProgress(
                $"ADMISSION tick={tick} result=held reason=acceptance-engine-circuit goal={goal.Id.Value[..8]} health={health!.Health}",
                changedGoalLines);
            return true;
        }
        if (driver.TryHoldRepeatSoloAcceptance(goal, policy, health) is { } repeatHold)
        {
            RecordRepeatGateHold(repeatHold, results, tick, changedGoalLines, recordProgress);
            return true;
        }
        var replay = driver.TryReplayPassedAcceptance(goal, policy);
        if (replay is null)
            return true;
        results[goal.Id.Value] = new ParallelLandingOutcome(replay, null);
        changedGoalIds.Add(goal.Id);
        recordProgress($"ADMISSION tick={tick} result=replayed goal={goal.Id.Value[..8]} gatesLaunched=0", changedGoalLines);
        return true;
    }

    internal static void RecordRepeatGateHold(ConductorAdvanceResult repeatHold,
        Dictionary<string, ParallelLandingOutcome> results, int tick, List<string> changedGoalLines,
        Action<string, List<string>> recordProgress) =>
        RecordRepeatGateHold(repeatHold, results, tick, line => recordProgress(line, changedGoalLines));

    internal static void RecordRepeatGateHold(ConductorAdvanceResult repeatHold,
        Dictionary<string, ParallelLandingOutcome> results, int tick, Action<string> recordProgress)
    {
        results[repeatHold.GoalId] = new ParallelLandingOutcome(repeatHold, SlotIndex: null);
        var held = (ConductorAdvanceOutcome.Held)repeatHold.Outcome;
        var reason = held.Decision!.DiscriminatingEvidence;
        var detail = reason == AcceptanceCriterionEvidence.RefusedCarryAdmissionReason
            ? $" detail={ConductorDiagnosticText.SanitizeReason(held.Reason)}" : string.Empty;
        recordProgress($"ADMISSION tick={tick} result=held reason={reason} goal={repeatHold.GoalId[..8]} gatesLaunched=0{detail}");
    }

    internal static Goal[] ExcludeRefusedCarryHolds(IReadOnlyList<Goal> goals,
        IReadOnlyDictionary<string, ParallelLandingOutcome> outcomes) =>
        goals.Where(goal => !HasRefusedCarryHold(goal.Id, outcomes)).ToArray();

    internal static bool HasRefusedCarryHold(GoalId goalId,
        IReadOnlyDictionary<string, ParallelLandingOutcome> outcomes) =>
        outcomes.TryGetValue(goalId.Value, out var outcome) && IsRefusedCarryHold(outcome.Result);

    internal static bool IsRefusedCarryHold(ConductorAdvanceResult result) =>
        result.Outcome is ConductorAdvanceOutcome.Held
            { Decision.DiscriminatingEvidence: AcceptanceCriterionEvidence.RefusedCarryAdmissionReason };

    internal static ConductorAdvanceResult? CircuitHold(
        Goal goal, ConductorAutonomyPolicy policy, AcceptanceEngineHealthSnapshot? health) =>
        ConductorBatchLoop.IsAcceptanceEngineCircuitHoldRequired(goal.Status, health)
            ? Held(goal, policy, 1, "acceptance-engine-circuit",
                ConductorBatchLoop.BuildAcceptanceEngineHoldReason(health!),
                [new("goalStatus", goal.Status.ToString()), new("health", health!.Health.ToString()),
                    new("landingSha", health.LandingSha ?? string.Empty),
                    new("failureReason", health.FailureReason ?? string.Empty),
                    new("receiptReference", health.ReceiptReference ?? string.Empty)])
            : null;

    internal static ConductorAdvanceResult Complete(
        ConductorDriver driver,
        ConductorParallelAcceptanceRunResult run,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceAttempt attempt,
        out bool evidenceMutationLeaseHeld)
    {
        run = run with { Acceptance = run.Acceptance! with { AttemptId = attempt.AttemptId } };
        evidenceMutationLeaseHeld = false;
        // A pass published between draining and admission still needs replay custody and freshness.
        if (attempt.ReconciledAt is not null && run.Acceptance!.Passed)
            return driver.TryReplayPassedAcceptance(run.Candidate.Goal, policy) ??
                Held(run.Candidate.Goal, policy, 2, "passed-receipt-no-longer-replayable",
                    "Passed receipt is no longer replayable; fresh validation required.",
                    [new("attemptId", attempt.AttemptId), new("attemptOutcome", attempt.Outcome.ToString()),
                        new("reconciledAt", attempt.ReconciledAt.Value.ToString("O")),
                        new("branchHeadSha", attempt.BranchHeadSha ?? string.Empty),
                        new("mainHeadSha", attempt.MainHeadSha ?? string.Empty), new("replayEligible", "false")]);
        return driver.CompleteParallelLandingAcceptance(run.Candidate, policy, run.Acceptance!, out evidenceMutationLeaseHeld);
    }

    internal static void ReconcileUnlessReused(
        AgentOrchestratorKernel kernel,
        Goal goal,
        ConductorParallelAcceptanceRunResult run,
        ConductorParallelAcceptanceAttempt attempt)
    {
        if (attempt.ReconciledAt.HasValue)
        {
            if (attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Passed)
                throw new InvalidOperationException(
                    $"Only a passed acceptance attempt may be reused after reconciliation: {attempt.AttemptId}.");
            return;
        }
        ConductorBatchLoop.ReconcileParallelAcceptanceTerminalState(kernel, goal, run, attempt);
    }

    private static ConductorAdvanceResult Held(Goal goal, ConductorAutonomyPolicy policy,
        int rung, string evidence, string reason, IReadOnlyList<PolicyDecisionFact> facts) =>
        new(goal.Id.Value, goal.Id.Value[..8], policy.Name,
            new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, reason)
            {
                Owner = ConductorHoldOwner.None,
                Decision = new PolicyDecisionRecord("acceptance-receipt-replay", "Hold", rung, evidence, reason,
                    Array.AsReadOnly<PolicyDecisionFact>([new("goalId", goal.Id.Value), .. facts]))
            });
}
