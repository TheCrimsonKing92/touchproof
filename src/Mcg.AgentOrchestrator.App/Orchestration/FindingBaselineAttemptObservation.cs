using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// A live attempt already owns selection. Read its authority before deriving its inputs again.
internal static class FindingBaselineAttemptObservation
{
    internal static FailedGoalFindingObservation Pending(string source, string attemptId) =>
        FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingEvidencePending,
            $"Background {source} focused evidence is running in attempt {attemptId}.")
            with { HoldOwner = ConductorHoldOwner.BackgroundAttempt };

    internal static FailedGoalFindingObservation? Read(ConductorDriver driver, Goal goal, ConductorAutonomyPolicy policy)
    {
        // Another failed task changes recovery authority even if this attempt is still live.
        if (goal.Tasks.Count(task => task.Status == WorkTaskStatus.Failed) != 1) return null;
        var candidateSha = driver.ReadRecoveryCandidateRevision(goal);
        if (!ConductorGitRevisionReader.IsValid(candidateSha)) return null;
        foreach (var task in goal.Tasks.Where(task => task.Status == WorkTaskStatus.Failed && task.LastVerification is not null))
        {
            if (!WorkerResultBlockers.AssessSubscriptionVerification(task, task.LastVerification!).AllowsCompletion ||
                !WorkerResultBlockers.TryFindReviewFindingRound(task.LastVerification, out var round, out _, task.RequiredRole) ||
                !VerifyingFindingCurrency.IsCurrent(goal, task, task.LastVerification!)) continue;
            var fingerprint = ConductorDriver.BuildFindingRoundFingerprint(task, round);
            var attempt = driver._focusedEvidenceAttemptCoordinator.ReadLiveFindingBaselineAttempt(
                goal.Id, candidateSha!, fingerprint, policy.Name);
            if (attempt is { CandidateEvidenceBeforeBaseline: not null, FocusedExecutionBasisIdentity: not null } &&
                attempt.FocusedExecutionBasisIdentity == ConductorDriver.BuildFindingEvidenceExecutionBasisIdentity(driver._getFindingEvidenceEngineSettings(goal)))
                return Pending("finding-baseline-arm", attempt.AttemptId);
        }
        return null;
    }
}

internal static class FindingEvidencePendingObservation
{
    internal static FailedGoalFindingObservation AttemptDidNotRun(
        string source, ConductorParallelAcceptanceAttempt attempt) =>
        FailedGoalFindingObservation.Observed(
            FailedGoalFindingObservationKind.FindingEvidencePending,
            $"Background {source} focused evidence did not run ({attempt.Outcome}); " +
            $"retry on next conduct tick. attempt={attempt.AttemptId}: " +
            (attempt.Detail ?? "no result artifact was produced")) with
        {
            HoldOwner = attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot
                ? ConductorHoldOwner.WorkerCapacity
                : ConductorHoldOwner.None
        };

    internal static FailedGoalFindingObservation AttributionPendingChangedFileRead(string candidateSha) =>
        FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingEvidencePending,
            $"Failure-source attribution for candidate {candidateSha} is pending a current changed-file read.")
            with { HoldOwner = ConductorHoldOwner.BackgroundAttempt };

    internal static FailedGoalFindingObservation CandidateRerunRequestPending() =>
        FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingEvidencePending,
            "The candidate re-run was GREEN; another distinct request from the same finding round remains pending.")
            with { HoldOwner = ConductorHoldOwner.BackgroundAttempt };
}
