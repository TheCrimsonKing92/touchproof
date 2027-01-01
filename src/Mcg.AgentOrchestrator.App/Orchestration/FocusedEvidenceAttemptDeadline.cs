using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class FocusedEvidenceAttemptDeadline
{
    internal const string OverdueDetailPrefix = "focused-evidence-overdue";
    internal static readonly int DefaultGraceSeconds = new RemoteFocusedEvidenceSettings().GraceSeconds;

    internal static TimeSpan? PriorLaunchPendingHoldAge(Goal goal, DateTimeOffset utcNow)
    {
        if (goal.CurrentHold is not { } hold || !Enum.IsDefined(typeof(GoalLifecycleState), hold.State))
            return null;

        // Pre-review records the detail directly. Finding evidence prefixes it with a source token.
        const string lead = FocusedEvidenceDeadlineCapturePendingException.ReasonCode +
            ": waiting for the focused-evidence launch deadline. capture=";
        var detail = hold.Blocker;
        if (!detail.StartsWith(lead, StringComparison.Ordinal))
        {
            var separator = detail.IndexOf(": ", StringComparison.Ordinal);
            if (separator <= 0 || detail[..separator].Any(c => c == ':' || char.IsWhiteSpace(c)) ||
                !detail.AsSpan(separator + 2).StartsWith(lead, StringComparison.Ordinal))
                return null;
        }

        return utcNow > hold.StartedAt ? utcNow - hold.StartedAt : TimeSpan.Zero;
    }

    internal static TimeSpan BoundFor(ConductorParallelAcceptanceAttempt attempt)
    {
        var checkTimeout = attempt.FocusedEvidenceDeadlineCheckTimeoutSeconds is { } seconds
            ? TimeSpan.FromSeconds(seconds)
            : AcceptanceCheckTimeouts.FallbackDefault;
        var grace = TimeSpan.FromSeconds(attempt.FocusedEvidenceDeadlineGraceSeconds ?? DefaultGraceSeconds);
        var cleanupMargin = attempt.FocusedEvidenceDeadlineCleanupMarginSeconds is { } marginSeconds
            ? TimeSpan.FromSeconds(marginSeconds)
            : RemoteFirstFocusedEvidence.PhaseCleanupMargin;
        var armBudget = OneArmBound(checkTimeout, grace, cleanupMargin);
        // The holder runs the baseline or source-reverted arm after the candidate arm.
        var hasSecondArm = attempt.RunsFocusedEvidenceBaselineArm ||
            attempt.FocusedEvidenceNegativeControl == FindingEvidenceNegativeControl.RevertSrc;
        return hasSecondArm ? armBudget + armBudget : armBudget;
    }

    internal static TimeSpan OneArmBound(FocusedEvidenceDeadlineCaptureStep.Values values) =>
        OneArmBound(TimeSpan.FromSeconds(values.CheckTimeoutSeconds), TimeSpan.FromSeconds(values.GraceSeconds),
            TimeSpan.FromSeconds(values.CleanupMarginSeconds));

    private static TimeSpan OneArmBound(TimeSpan checkTimeout, TimeSpan grace, TimeSpan cleanupMargin) =>
        checkTimeout + grace + cleanupMargin + checkTimeout;

    internal static bool IsOverdue(ConductorParallelAcceptanceAttempt attempt, DateTimeOffset now,
        out TimeSpan elapsed, out TimeSpan bound)
    {
        elapsed = now - attempt.StartedAt;
        bound = BoundFor(attempt);
        return elapsed > bound;
    }

    internal static bool IsOverdueCancellation(ConductorParallelAcceptanceAttempt attempt) =>
        attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.Cancelled &&
        attempt.Detail?.StartsWith(OverdueDetailPrefix, StringComparison.Ordinal) == true;

    internal static (ConductorParallelAcceptanceCandidate Candidate, ConductorFocusedEvidenceRequestContext Context)
        CreatePreReviewRequest(Goal goal, PreReviewEvidenceContext context, ConductorAutonomyPolicy policy,
            Func<Goal, AcceptanceGateEngineSettings> getSettings)
    {
        AcceptanceGateEngineSettings? deadlineSettings = null;
        var (candidate, requestContext) = RetainedFailedFocusedEvidenceReader.CreatePreReviewRequest(
            goal, context, policy, evidenceGoal => deadlineSettings = getSettings(evidenceGoal));
        return (candidate, requestContext with { DeadlineEngineSettings = deadlineSettings });
    }

    internal static FocusedEvidenceRunResult? CreatePreReviewTimeout(
        ConductorParallelAcceptanceAttemptDecision decision, string request)
    {
        if (decision.Kind != ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun ||
            decision.Attempt.Detail is not { } detail || !IsOverdueCancellation(decision.Attempt))
            return null;

        return new FocusedEvidenceRunResult(request, Accepted: true, Passed: false, Summary: detail,
            Checks: [new AcceptanceCheckResult($"acceptance-check-timeout: {OverdueDetailPrefix}",
                false, 1, detail, FailureClassification: AcceptanceShardCompletionPredicates.TimedOut)]);
    }
}
