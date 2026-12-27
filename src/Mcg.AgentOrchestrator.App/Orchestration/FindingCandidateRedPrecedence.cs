using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FindingCandidateRedPrecedence
{
    internal static FailedGoalFindingObservation? TryRoute(
        ConductorDriver driver, Goal goal, TaskSpec task, IReadOnlyList<FindingEvidenceRequestGroup> groups,
        string candidateSha, string round, RecoveryFailureSourceVerdictMemo.RevisionPair? revisions,
        Action<IEnumerable<FindingEvidenceBatch>, FindingEvidenceReceipt> supersede)
    {
        if (!ConductorGitRevisionReader.IsValid(candidateSha)) return null;

        // Current-round replay owns its execution accounting and source-repair witness.
        var developer = ConductorDriver.FindUpstreamDeveloperTask(goal, task);
        var lastPass = developer?.VerificationHistory.LastOrDefault(record => record.Succeeded);
        // Replaying a receipt in a later verification does not reopen an answered red.
        var receipts = task.VerificationHistory
            .SelectMany(record => record.FindingEvidenceReceipts ?? [], (record, receipt) => (record, receipt))
            .DistinctBy(pair => pair.receipt.ReceiptId)
            .Where(pair => lastPass is null || lastPass.CompletedAt <= pair.record.CompletedAt)
            .Select(pair => pair.receipt)
            .Reverse();
        foreach (var receipt in receipts)
        {
            if (receipt is not { Accepted: true, Passed: false, Arms: { } arms } ||
                receipt.FindingRoundFingerprint == round ||
                !string.Equals(receipt.CandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase) ||
                receipt.Request is not { NegativeControl: null, Mutation: null, RevertPaths: null or { Count: 0 } } ||
                arms.Count(arm => arm.Arm == FindingEvidenceArm.Candidate) != 1 ||
                arms.Any(arm => arm.Disposition is FindingEvidenceArmDisposition.ApparatusFailure
                    or FindingEvidenceArmDisposition.Inconclusive))
                continue;

            var candidate = arms.Single(arm => arm.Arm == FindingEvidenceArm.Candidate);
            if (candidate is not { Accepted: true, Passed: false, Disposition: FindingEvidenceArmDisposition.Red,
                    FailingTestIdentities.Count: > 0 } ||
                !string.Equals(candidate.Sha, candidateSha, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var group in groups)
            {
                if (group.TypedRequest.Repository != receipt.Request.Repository ||
                    !group.Findings.Any(finding => FindingEvidenceCandidateAttribution.IsDeveloperOwnedFindingAnchor(finding.Location.File)) ||
                    !candidate.FailingTestIdentities.Any(test => group.TypedRequest.Selections.Any(selection =>
                        FindingEvidenceFailureSelectionMatch.Matches(test, selection.TestClass.Trim()))))
                    continue;

                var batch = new FindingEvidenceBatch(group.Identity, group.Request, group.TypedRequest, group.Findings, [group]);
                var attribution = driver.TryAttributeActionableCandidateRed(goal, candidateSha, arms, batch, revisions);
                if (attribution is null) continue;

                supersede(FindingEvidenceRoundPlanner.BuildFindingEvidenceBatches(groups), receipt);
                return ConductorDriver.BuildActionableCandidateRedDecision(goal, task, candidateSha, receipt.ReceiptId,
                    attribution, $"request_identity={group.Identity}; receipt_round={receipt.FindingRoundFingerprint}; current_round={round};");
            }
        }
        return null;
    }
}
