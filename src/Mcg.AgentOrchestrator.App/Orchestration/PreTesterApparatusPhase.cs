using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreTesterApparatusPhase
{
    internal static string? Classify(FocusedEvidenceRunResult? evidence) =>
        Classify(evidence, evidence?.Arms?.FirstOrDefault(arm => arm.Arm == FindingEvidenceArm.Candidate));

    internal static string? Classify(FocusedEvidenceRunResult? evidence, FocusedEvidenceArmRunResult? candidate)
    {
        if (evidence is null || candidate is null || candidate.Checks.Any(check => check.ExecutedTestCount > 0))
            return null;

        const string marker = "reason=lane-stalled";
        var buildTimeout = false;
        var environmentalFailure = false;
        foreach (var check in evidence.Checks.Concat(candidate.Checks))
        {
            if (check.Passed) continue;
            if (check.FailureClassification == AcceptanceFailureClassifications.BuildPhaseTimeout)
            {
                if (check.ResultSummary?.Contains(marker, StringComparison.Ordinal) == true ||
                    check.OutputTail?.Contains(marker, StringComparison.Ordinal) == true)
                    return "build-silence";
                buildTimeout = true;
            }
            else if (AcceptanceFailureClassifications.IsEnvironmentalApparatus(check.FailureClassification))
                environmentalFailure = true;
        }

        if (buildTimeout) return "build-deadline";
        if (candidate.Checks.All(check => check.TestResultPaths is not { Count: > 0 } &&
                                         check.NormalizedTestResultPaths is not { Count: > 0 }))
            return "result-absent";
        return environmentalFailure ? "other-apparatus" : null;
    }
}
