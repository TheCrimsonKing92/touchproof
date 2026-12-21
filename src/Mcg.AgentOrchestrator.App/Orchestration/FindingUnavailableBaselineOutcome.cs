using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class FindingUnavailableBaselineOutcome
{
    private readonly string _candidateReceiptId;
    private readonly string? _rerunReceiptId;
    private readonly FindingEvidenceArmReceipt _candidate;

    private FindingUnavailableBaselineOutcome(
        string candidateReceiptId, string? rerunReceiptId, FindingEvidenceArmReceipt candidate)
    {
        _candidateReceiptId = candidateReceiptId;
        _rerunReceiptId = rerunReceiptId;
        _candidate = candidate;
    }

    internal static FindingUnavailableBaselineOutcome? TryChoose(
        string candidateSha, FindingEvidenceArmReceipt? baselineArm, bool rerunAccepted,
        FindingEvidenceArmReceipt? rerunCandidate, string candidateReceiptId, string? rerunReceiptId) =>
        rerunAccepted && rerunCandidate is
        {
            Arm: FindingEvidenceArm.Candidate,
            Accepted: true,
            Disposition: FindingEvidenceArmDisposition.Red,
            Passed: false,
            FailingTestIdentities.Count: > 0
        } && string.Equals(rerunCandidate.Sha, candidateSha, StringComparison.OrdinalIgnoreCase) &&
            FindingBaselineArmBinding.GetMissingReason(candidateSha, baselineArm) is not null
            ? new FindingUnavailableBaselineOutcome(candidateReceiptId, rerunReceiptId, rerunCandidate)
            : null;

    internal static FailedGoalFindingObservation? ReplayConfirmedRed(
        ConductorDriver driver, Goal goal, TaskSpec requestingTask, string candidateSha, FindingEvidenceBatch batch,
        FindingEvidenceRequestReceipt terminal, string candidateReceiptId, bool repeatedRed,
        FindingEvidenceArmReceipt? baselineArm)
    {
        if (terminal.Decision != FindingEvidenceRequestReceiptDecision.CandidateRerunRed || repeatedRed ||
            FindingBaselineRecovery.HasBoundedBaselineAbsence(goal, requestingTask.Id, terminal.RequestGuard, candidateReceiptId))
        {
            return null;
        }

        // The terminal confirms reproduction. The original receipt retains the candidate arm for attribution.
        var originalReceipt = requestingTask.LastVerification?.FindingEvidenceReceipts
            ?.FirstOrDefault(receipt => receipt.ReceiptId == candidateReceiptId);
        var originalCandidate = originalReceipt?.Arms?.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Candidate);
        var outcome = TryChoose(candidateSha, baselineArm,
            originalReceipt is { Accepted: true }, originalCandidate, candidateReceiptId, terminal.ReceiptId);
        return outcome?.Route(driver, goal, requestingTask, candidateSha, batch, terminal.FindingRoundFingerprint) ??
            BuildUnroutable(candidateSha, batch, candidateReceiptId, terminal.ReceiptId);
    }

    internal FailedGoalFindingObservation Route(
        ConductorDriver driver, Goal goal, TaskSpec requestingTask, string candidateSha, FindingEvidenceBatch batch,
        string findingRoundFingerprint)
    {
        var attribution = FindingEvidenceCandidateAttribution.TryAttribute(candidateSha, [_candidate], batch, _ => true);
        if (attribution is null && batch.Members.Count > 1)
        {
            // The request that covers the whole batch can own a rerun failure without a narrower class match.
            var batchSelections = FindingEvidenceRoundPlanner.ExpandSelections(batch.TypedRequest.Selections).ToHashSet();
            var owner = batch.Members.FirstOrDefault(member => FindingEvidenceRoundPlanner.HasClassSet(member.TypedRequest) &&
                batchSelections.SetEquals(FindingEvidenceRoundPlanner.ExpandSelections(member.TypedRequest.Selections)));
            if (owner is not null)
                attribution = FindingEvidenceCandidateAttribution.TryAttribute(
                    candidateSha, [_candidate], batch with { Members = [owner] }, _ => true);
        }

        if (attribution is null)
            return BuildUnroutable(candidateSha, batch, _candidateReceiptId, _rerunReceiptId);

        var route = BuildRoute(goal, requestingTask, candidateSha, _candidateReceiptId, _rerunReceiptId, attribution);
        if (route.TargetTaskId is not null && _rerunReceiptId is not null)
            FindingRoundBatchCoordinator.RecordConfirmedCandidateRerun(driver, goal, requestingTask,
                batch, findingRoundFingerprint, attribution, _candidateReceiptId, _rerunReceiptId);
        return route;
    }

    internal static FailedGoalFindingObservation BuildRoute(Goal goal, TaskSpec requestingTask, string candidateSha,
        string candidateReceiptId, string? rerunReceiptId, ConductorDriver.ActionableCandidateRedAttribution attribution) =>
        ConductorDriver.BuildActionableCandidateRedDecision(goal, requestingTask, candidateSha, candidateReceiptId, attribution,
            $"Baseline unavailable; candidate_rerun_receipt_id={rerunReceiptId ?? "none"}.");

    private static FailedGoalFindingObservation BuildUnroutable(
        string candidateSha, FindingEvidenceBatch batch, string candidateReceiptId, string? rerunReceiptId) =>
        FailedGoalFindingObservation.Observed(
            FailedGoalFindingObservationKind.FindingOperatorEvidenceRequired,
            $"Candidate RED reproduced by re-run with baseline unavailable but no Developer-owned finding matched " +
            $"finding(s) {string.Join(',', batch.Findings.Select(finding => finding.StableId))} at candidate {candidateSha}; " +
            $"candidate_receipt_id={candidateReceiptId}; candidate_rerun_receipt_id={rerunReceiptId ?? "none"}; " +
            "baseline_receipt_id=none. No worker was dispatched.");
}
