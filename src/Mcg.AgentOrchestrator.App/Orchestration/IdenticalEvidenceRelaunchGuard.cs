using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class IdenticalEvidenceRelaunchGuard
{
    internal const string RefusalReason = "identical-relaunch-refused";

    internal static bool ShouldRefuse(
        PreReviewEvidenceRelaunchProvenance? previous,
        PreReviewEvidenceRelaunchProvenance proposed,
        FocusedEvidenceRunResult? evidence)
    {
        if (previous is not { SameBranchHead: true, SameFocusedEvidenceRequest: true,
                PriorResultClass: PreReviewEvidencePriorResultClass.TestFailure } ||
            proposed is not { SameBranchHead: true, SameFocusedEvidenceRequest: true,
                PriorResultClass: PreReviewEvidencePriorResultClass.TestFailure } ||
            evidence is not { Accepted: true, Passed: false, OutcomeReason: null or FindingEvidenceOutcomeReason.ValidEvidence
                or FindingEvidenceOutcomeReason.CandidateRed, Checks.Count: > 0 } ||
            proposed.PriorBranchHeadSha is not { } head || string.IsNullOrWhiteSpace(evidence.Request))
            return false;

        // A candidate failure can coexist with an unusable baseline that still needs a rerun.
        if (evidence.Arms?.Any(arm => arm is not { Accepted: true, Disposition:
                FindingEvidenceArmDisposition.Red or FindingEvidenceArmDisposition.Green, NotRunSelections: null or { Count: 0 } }) == true)
            return false;

        var candidate = evidence.Arms is { Count: > 0 } arms
            ? arms.FirstOrDefault(arm => arm.Arm == FindingEvidenceArm.Candidate)
            : new FocusedEvidenceArmRunResult(FindingEvidenceArm.Candidate, head,
                FindingEvidenceArmDisposition.Red, true, false, evidence.Summary, evidence.Checks);
        if (candidate is not { Disposition: FindingEvidenceArmDisposition.Red, Passed: false, Checks.Count: > 0 } ||
            !string.Equals(candidate.Sha, head, StringComparison.OrdinalIgnoreCase) ||
            candidate.Checks.Any(check => check is null))
            return false;

        var classes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in evidence.Request.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var selections = ConductorDriver.ParseDispositionSelections(part);
            if (selections.Count == 0) return false;
            foreach (var selection in FindingEvidenceRoundPlanner.ExpandSelections(selections))
            {
                if (!FindingEvidenceFilterSyntax.TryGetExpandableClass(selection.TestClass, out var testClass, out _))
                    return false;
                classes.Add(testClass);
            }
        }

        var receipt = ConductorDriver.CreateFindingEvidenceArmReceipt(candidate);
        return FindingEvidenceTrxCoverage.HasContentBoundRedTrxCoverage(receipt, classes);
    }
}
