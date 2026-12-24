namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class IdenticalEvidenceRelaunchGuard
{
    internal const string RefusalReason = "identical-relaunch-refused";

    internal static bool ShouldRefuse(
        PreReviewEvidenceRelaunchProvenance? previous,
        PreReviewEvidenceRelaunchProvenance proposed) =>
        previous is { SameBranchHead: true, SameFocusedEvidenceRequest: true } &&
        proposed is { SameBranchHead: true, SameFocusedEvidenceRequest: true,
            PriorResultClass: not PreReviewEvidencePriorResultClass.Passed };
}
