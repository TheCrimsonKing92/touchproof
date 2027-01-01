using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorParallelAcceptanceAttemptCoordinator
{
    private static string HashReplayResult(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    internal bool HasPassedReconciledReceipt(string goalId) =>
        TryReadLatest(goalId) is { RegateRequestedAt: null } attempt &&
        PassedReceiptReplayVerdict.IsPassedReconciled(attempt);

    // Historical proof can defer scheduling across main drift, but cannot authorize
    // landing. Keep the existing receipt and test-evidence checks under writer custody.
    internal ConductorParallelAcceptanceAttempt? ReadHistoricalFullPass(ConductorParallelAcceptanceCandidate candidate)
    {
        var goalId = candidate.Goal.Id.Value;
        if (!HasPassedReconciledReceipt(goalId)) return null;
        var directory = Path.Combine(_rootDirectory, goalId);
        using var custody = _tryAcquireAttemptWriterLease(directory, TimeSpan.Zero);
        if (custody is null) return null;
        var latest = TryReadLatest(goalId);
        if (latest is null) return null;
        var attempt = ReadCanonicalAttempt(latest.MetadataPath, goalId);
        return EvaluatePassedReceipt(attempt, candidate, PassedReceiptReplayPairPolicy.BranchOnly).Replayable
            ? attempt : null;
    }

    internal static bool IsEligibleFailedPreReviewAttempt(ConductorParallelAcceptanceAttempt? attempt, string goalId) =>
        attempt is { Kind: PreReviewEvidenceDispatchKind, ReconciledAt: not null, CompletedAt: not null,
            Outcome: ConductorParallelAcceptanceAttemptOutcome.Failed, SupersededBy: null,
            InvalidatedAt: null, RegateRequestedAt: null } &&
        attempt.GoalId == goalId && !string.IsNullOrWhiteSpace(attempt.BranchHeadSha);

    internal bool TryRequestFailedPreReviewRegate(Goal goal, string expectedAttemptId, string expectedCandidate,
        Func<string?> currentCandidate)
    {
        var directory = Path.Combine(_rootDirectory, goal.Id.Value);
        using var custody = _tryAcquireAttemptWriterLease(directory, TimeSpan.Zero);
        if (custody is null) return false;
        lock (MetadataWriteGate)
        {
            var latest = TryReadLatest(goal.Id.Value);
            if (latest is null || latest.AttemptId != expectedAttemptId) return false;
            var attempt = ReadCanonicalAttempt(latest.MetadataPath, goal.Id.Value);
            if (attempt.AttemptId != expectedAttemptId || IsCapacityReservingAttempt(attempt) ||
                !IsEligibleFailedPreReviewAttempt(attempt, goal.Id.Value) ||
                !string.Equals(attempt.BranchHeadSha, expectedCandidate, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(expectedCandidate, currentCandidate(), StringComparison.OrdinalIgnoreCase))
                return false;

            WriteAttemptFile(attempt with { RegateRequestedAt = _utcNow() });
            return true;
        }
    }

    internal bool TryInvalidatePassedReceipt(Goal goal, string expectedAttemptId, string expectedCandidate,
        ConductorEvidenceSupersessionCause cause, string detail, Func<string?> currentCandidate)
    {
        var directory = Path.Combine(_rootDirectory, goal.Id.Value);
        using var custody = _tryAcquireAttemptWriterLease(directory, TimeSpan.Zero);
        if (custody is null) return false;
        lock (MetadataWriteGate)
        {
            var latest = TryReadLatest(goal.Id.Value);
            if (latest is null || latest.AttemptId != expectedAttemptId) return false;
            var attempt = ReadCanonicalAttempt(latest.MetadataPath, goal.Id.Value);
            if (IsCapacityReservingAttempt(attempt)) return false;
            var candidate = currentCandidate();
            if ((PassedGateRegateAdmission.Resolve(goal, attempt, candidate) is null &&
                 !(cause == ConductorEvidenceSupersessionCause.CandidateChanged &&
                   IsDeliveredReceiptForRegate(goal, attempt, candidate))) ||
                !string.Equals(attempt.BranchHeadSha, expectedCandidate, StringComparison.OrdinalIgnoreCase)) return false;
            WriteAttemptFile(attempt with
            {
                RegateRequestedAt = _utcNow(), SupersessionCause = cause,
                Detail = detail
            });
            return true;
        }
    }

    // A delivery hold also owns a passed receipt, but is not an operator-adjudication hold.
    private static bool IsDeliveredReceiptForRegate(Goal goal, ConductorParallelAcceptanceAttempt attempt, string? candidate) =>
        DeliveredForReviewHold.IsCurrent(goal) && goal.DeliveredForReview is { } delivery &&
        attempt is { Outcome: ConductorParallelAcceptanceAttemptOutcome.Passed, ReconciledAt: not null,
            SupersededBy: null, ReplayLandedAt: null, RegateRequestedAt: null } &&
        attempt.GoalId == goal.Id.Value && attempt.Kind == GateDispatchKind && attempt.AttemptId == delivery.GateAttemptId &&
        string.Equals(attempt.BranchHeadSha, delivery.PushedCommit, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(attempt.BranchHeadSha, candidate, StringComparison.OrdinalIgnoreCase);

    // Evidence satisfaction is deliberately absent: answering an operator wait must not
    // invalidate the gate that created it. Changes to the obligations themselves do.
    // Provenance and finding id are audit fields rewritten by every rebind; candidate
    // binding is checked independently by the exact-pair checks.
    internal static string? BuildReplayContextFingerprint(Goal goal)
    {
        if (goal.AuthoritativeRefinedSpecVersion is not { } version)
            return null;
        var context = new
        {
            goal.Id, Brief = goal.AuthoritativeBrief, version.Version, version.BriefVersion,
            version.Spec.BehavioralContract, version.Spec.AcceptanceCriteria,
            version.Spec.VerificationClass, version.Spec.Decisions,
            version.Spec.OperatorOwnedAcceptanceCriteria, version.Spec.AcceptanceGateOwnedAcceptanceCriteria,
            // Supported waivers change authority without creating a refined-spec version.
            EffectiveCriteria = EffectiveAcceptanceCriteriaVersion.ComputeForGoal(goal),
            Tasks = goal.Tasks.OrderBy(task => task.Id.Value, StringComparer.Ordinal).Select(task => new
            {
                task.Id, task.Description, task.RequiredRole, task.Status, task.VerificationPlan,
                task.LatestRetryAt, task.CriterionRetryCount,
                // Restore materializes the authoritative text into FullStandard*.
                // Hash that same representation before and after reload; keep all
                // other verification fields, including authority and failure data.
                LastVerification = task.LastVerification is { } verification ? verification with
                {
                    FullStandardOutput = verification.FullStandardOutput ?? verification.AuthoritativeStandardOutput,
                    FullStandardError = verification.FullStandardError ?? verification.AuthoritativeStandardError
                } : null,
                task.LastExecution, task.LastDispatch
            }),
            Obligations = goal.CriterionEvidenceObligations.OrderBy(item => item.Id, StringComparer.Ordinal)
                .Select(item => new { item.Id, item.CriterionVersion, item.CriterionIndex,
                    item.Criterion, item.Owner, item.RequiredScope, item.Phase, item.ObservationScope,
                    item.ReplacementObligationId, item.ReplacementOwner })
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(context)))).ToLowerInvariant();
    }

    // This operation cannot launch. Keep writer custody until the consumer has applied
    // the receipt, so another tick cannot supersede or apply it between read and landing.
    internal ConductorAdvanceResult? ReplayPassedReconciledReceipt(
        ConductorParallelAcceptanceCandidate currentCandidate,
        Func<ConductorParallelAcceptanceAttemptDecision, ConductorAdvanceResult?> apply,
        Func<ConductorParallelAcceptanceAttemptDecision, bool>? reconcileEvidence = null)
    {
        var goalId = currentCandidate.Goal.Id.Value;
        var observed = TryReadLatest(goalId);
        if (observed is null || !PassedReceiptReplayVerdict.IsPassedReconciled(observed))
            return null;
        var directory = Path.Combine(_rootDirectory, goalId);
        using var custody = _tryAcquireAttemptWriterLease(directory, TimeSpan.Zero);
        if (custody is null)
            throw new AcceptanceArtifactWriterLeaseBusyException(directory, observed.AttemptId);
        var latest = TryReadLatest(goalId);
        if (latest is null || latest.AttemptId != observed.AttemptId)
            return null;
        var attempt = ReadCanonicalAttempt(latest.MetadataPath, goalId);
        if (attempt.ReplayLandedAt is not null)
        {
            var reason = $"Receipt {attempt.AttemptId} already landed; awaiting lifecycle reconciliation.";
            return new ConductorAdvanceResult(goalId, currentCandidate.GoalPrefix, attempt.PolicyName ?? "replay",
                new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, reason)
                {
                    Decision = new PolicyDecisionRecord("acceptance-receipt-replay", "Hold", 3,
                        "receipt-already-landed", reason, Array.AsReadOnly<PolicyDecisionFact>(
                        [new("goalId", goalId), new("attemptId", attempt.AttemptId),
                            new("attemptOutcome", attempt.Outcome.ToString()),
                            new("replayLandedAt", attempt.ReplayLandedAt.Value.ToString("O")),
                            new("branchHeadSha", attempt.BranchHeadSha ?? string.Empty),
                            new("mainHeadSha", attempt.MainHeadSha ?? string.Empty)]))
                });
        }
        var verdict = EvaluatePassedReceipt(attempt, currentCandidate, PassedReceiptReplayPairPolicy.MainAdvanceCarry);
        if (verdict.PendingGateEvidence is { } pending)
        {
            var replay = ConductorParallelAcceptanceAttemptDecision.Replayed(attempt, verdict.Run!);
            var failure = reconcileEvidence?.Invoke(replay) == true
                ? PassedReceiptReplayVerdict.CheckAfterReconciliation(attempt, currentCandidate.Goal)
                : pending;
            if (failure is not null)
                verdict = PassedReceiptReplayVerdict.Rejected(failure);
        }

        _replayVerdictObservedForTests?.Invoke("landing", verdict);
        if (!verdict.Replayable)
            return null;
        var decision = ConductorParallelAcceptanceAttemptDecision.Replayed(attempt, verdict.Run!);
        var result = apply(decision);
        if (result?.Outcome is ConductorAdvanceOutcome.Executed { Description: var message } &&
            message.StartsWith("Landed:", StringComparison.Ordinal))
            WriteAttemptFile(ReadCanonicalAttempt(attempt.MetadataPath, goalId) with { ReplayLandedAt = _utcNow() });
        return result;
    }

    private static bool HasReplayProof(ConductorParallelAcceptanceAttempt attempt, Goal goal) =>
        PassedReceiptReplayVerdict.HasReplayProof(attempt, goal);

    private PassedReceiptReplayVerdict EvaluatePassedReceipt(ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate, PassedReceiptReplayPairPolicy pairPolicy) =>
        PassedReceiptReplayVerdict.Evaluate(attempt, candidate, pairPolicy,
            // Registration owns the result location.
            Path.Combine(_rootDirectory, attempt.GoalId, attempt.AttemptId + ".result.json"),
            ReadAllTextSharedWithRetry, HashReplayResult, JsonOptions,
            () => SameFocusedEvidenceRequest(attempt, null, null) && attempt.FindingRoundFingerprint is null,
            () => _executionDirectory is not null &&
                GoalOperationJournal.HasRefusedCarryHoldForPair(_executionDirectory, candidate.Goal, attempt));

    private ConductorParallelAcceptanceAttemptDecision? TryReusePassedReconciledAttempt(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        string dispatchKind,
        string? focusedEvidenceRequest,
        ConductorFocusedEvidenceRequestContext? requestContext,
        out PassedReceiptReplayVerdict.Rejection? failure)
    {
        failure = null;
        if (!PassedReceiptReplayVerdict.IsGateReceipt(attempt))
            return null;

        var verdict = dispatchKind == GateDispatchKind && focusedEvidenceRequest is null && requestContext is null
            ? EvaluatePassedReceipt(attempt, candidate, PassedReceiptReplayPairPolicy.Exact)
            : PassedReceiptReplayVerdict.IncompatibleDispatch(dispatchKind);
        _replayVerdictObservedForTests?.Invoke("launch", verdict);
        failure = verdict.Failure;
        return verdict.Replayable ? ConductorParallelAcceptanceAttemptDecision.Replayed(attempt, verdict.Run!) : null;
    }
}
