using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ReviewFindingScopeGrantRoute
{
    private const string Attribution = "review-finding-scope-grant";

    internal static bool IsReviewerRequest(HumanInputRequest? request) =>
        request?.BlockerFingerprint?.StartsWith(Attribution + ":", StringComparison.Ordinal) == true;

    internal static bool TryObserve(AgentOrchestratorKernel? kernel, Goal goal, VerifyingFindingTrigger trigger,
        out FailedGoalFindingObservation observation, out ReviewRetryRoute? route,
        out IReadOnlyList<ReviewFinding> grantedFindings)
    {
        observation = FailedGoalFindingObservation.None;
        route = null;
        var task = trigger.TriggeringTask;
        grantedFindings = [];
        if (task.RequiredRole == AgentRole.Reviewer && kernel is not null &&
            AwaitScope(kernel, goal, task, out observation, out grantedFindings))
            return true;

        if (task.RequiredRole is AgentRole.Reviewer or AgentRole.Tester)
            route = grantedFindings.Count > 0
                ? new ReviewRetryRoute(AgentRole.Developer, false, "Reviewer finding scope granted")
                : ReviewFindingRetryRouteResolver.Resolve(goal, task, trigger.Finding);
        return false;
    }

    private static bool AwaitScope(AgentOrchestratorKernel kernel, Goal goal, TaskSpec reviewer,
        out FailedGoalFindingObservation observation, out IReadOnlyList<ReviewFinding> grantedFindings)
    {
        observation = FailedGoalFindingObservation.None;
        grantedFindings = [];
        var verification = reviewer.LastVerification!;

        var developer = goal.Tasks.TakeWhile(task => task.Id != reviewer.Id)
            .LastOrDefault(task => task.RequiredRole == AgentRole.Developer);
        if (developer is null) return false;

        var pending = kernel.HumanInputRequests.FirstOrDefault(request =>
            request.GoalId == goal.Id && request.TaskId == developer.Id && !request.IsCompleted && IsReviewerRequest(request));
        if (pending is not null)
        {
            observation = ScopeGrantPending(pending);
            return true;
        }

        var findings = AutoReviewRetryConvergenceBriefBuilder.ReadStructuredReviewFindingState(goal, reviewer);
        var blocking = ReviewFindings.GetOpenBlockingFindings(findings, goal.EffectiveAcceptanceCriteriaCorrections);
        var brief = goal.AuthoritativeBrief.Text;
        var prefix = $"{Attribution}:{reviewer.Id.Value}:{verification.CompletedAt.UtcTicks}:";
        string Fingerprint(ReviewFinding finding, string? file) =>
            $"{prefix}{Uri.EscapeDataString(finding.StableId)}:{file}";

        var owners = ReviewFindingRouting.Project(blocking);
        foreach (var owner in owners)
        {
            var finding = owner.Finding;
            var file = TesterFindingOwnerRoute.NormalizeLocationPath(finding.Location?.File);
            if (owner.TargetRole == AgentRole.Tester || file is null or "" or ReviewFindingConvergence.NoFileAnchor ||
                !AuthorScopeGrantEligibility.NeedsReviewerGrant(brief, file))
                continue;

            var fingerprint = Fingerprint(finding, file);
            var line = Regex.Match(finding.Location!.Region, @"(?<!\w)[Ll]?([0-9]+)\b").Groups[1].Value;
            var citation = line.Length == 0 ? file : $"{file}:{line}";
            var question = $"May I edit `{citation}` to resolve blocking Reviewer finding stable_id={finding.StableId}?";
            var result = kernel.RequestHumanInputDeduplicated(goal.Id, developer.Id, question,
                HumanWaitKind.SpecClarification, isAutoDefaultable: false, isDismissible: false,
                isAnswerRequired: true, isExternallyBlocked: false, questionFingerprint: fingerprint,
                blockerFingerprint: fingerprint, recordDuplicateSuppression: false);
            if (result.WasSuppressedByAnswer) continue;

            observation = ScopeGrantPending(result.Request);
            return true;
        }

        // Only a recorded grant for this verification can override the original owner route.
        var requests = kernel.HumanInputRequests.Where(request => request.GoalId == goal.Id &&
            request.TaskId == developer.Id && request.IsCompleted &&
            request.BlockerFingerprint?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .ToDictionary(request => new PolicyDecisionFact("requestId", request.Id.Value),
                request => request.BlockerFingerprint!);
        if (requests.Count == 0) return false;
        var grants = goal.Timeline.Reverse()
            .TakeWhile(entry => entry.Kind != ProgressKind.TaskRetried || entry.TaskId != developer.Id)
            .Select(entry => entry.TickOutcome?.Decision)
            .Where(decision => decision?.Action == AuthorScopeGrantEligibility.DecisionAction)
            .SelectMany(decision => decision!.Facts)
            .Where(requests.ContainsKey)
            .Select(fact => requests[fact]).ToHashSet(StringComparer.Ordinal);
        if (grants.Count > 0)
            grantedFindings = owners.Where(owner => owner.TargetRole == AgentRole.Developer ||
                grants.Contains(Fingerprint(owner.Finding, TesterFindingOwnerRoute.NormalizeLocationPath(owner.Finding.Location?.File))))
                .Select(owner => owner.Finding).ToArray();
        return false;
    }

    private static FailedGoalFindingObservation ScopeGrantPending(HumanInputRequest request) =>
        FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingStagnationDecisionRecorded,
            $"Awaiting Reviewer scope grant request={request.Id.Value} {request.Question}")
            with { Attribution = Attribution };
}
