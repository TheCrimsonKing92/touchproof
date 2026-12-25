using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class IdenticalEvidenceRelaunchGuard
{
    internal const string RefusalReason = "identical-relaunch-refused";

    internal static bool ShouldRefuse(
        PreReviewEvidenceRelaunchProvenance? previous,
        PreReviewEvidenceRelaunchProvenance proposed,
        Goal goal) =>
        previous is { SameBranchHead: true, SameFocusedEvidenceRequest: true } &&
        // A queued request must recheck its permit until it acquires a slot.
        proposed.PriorAttemptOutcome != ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot &&
        proposed is { SameBranchHead: true, SameFocusedEvidenceRequest: true,
            PriorResultClass: not PreReviewEvidencePriorResultClass.Passed } &&
        !StartsUnstartedBaselineEpisode(goal, proposed);

    private static bool StartsUnstartedBaselineEpisode(Goal goal, PreReviewEvidenceRelaunchProvenance proposed)
    {
        // RecordUnstartedBaselineRed marks only the first Red for a head and failing set.
        // A repeated Red leaves the marker bound to the earlier attempt.
        return proposed.PriorResultClass == PreReviewEvidencePriorResultClass.TestFailure &&
            goal.Timeline.Any(evt => evt.Kind == ProgressKind.FindingEvidenceRequestRecorded &&
                evt.Message.StartsWith("finding-baseline-unstarted ", StringComparison.Ordinal) &&
                evt.Message.EndsWith($"; attempt={proposed.PriorAttemptId}", StringComparison.Ordinal));
    }
}
