using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static partial class CliCommandHandlers
{
    private static bool HandleAttentionAnswer(
        IReadOnlyList<string> parts, CliExecutionContext context, CollaborationItemStore store) =>
        HandleAttentionAnswer(parts, store, (_, _) => context);

    internal static bool HandleAttentionAnswer(IReadOnlyList<string> parts, CollaborationItemStore store,
        Func<string, CollaborationItem?, CliExecutionContext> loadContext)
    {
        parts = AttentionAnswerMetadata.StripAuthorHoldOverride(parts, out var overrideAuthorHold);
        parts = AttentionAnswerMetadata.StripSupersede(parts, out var reason);
        parts = AttentionAnswerMetadata.StripBriefEdits(parts, out var scopeGrant, out var allListed, out var criterionOwnerMapping);
        parts = OperatorIntentSubmissionOutput.StripJsonFlag(parts, out var emitAgentReadEnvelope);
        parts = OperatorIntentSubmissionWait.Strip(parts, out var waitSeconds);
        if (waitSeconds.HasValue && emitAgentReadEnvelope)
            throw new ArgumentException(CliCommandHelp.AttentionUsage);
        var answerParts = AttentionAnswerMetadata.WithoutAnswerMetadataFlags(parts, out var verdict);
        var amendmentDisposition = PlannerBriefAmendmentDispositions.ParseFlag(
            GetFlagValue(parts, PlannerBriefAmendmentWaitSpec.AmendmentFlag));
        var (route, cause) = AttentionAnswerMetadata.GetAnswerRoute(parts);
        if (answerParts.Count < 4)
            throw new ArgumentException(CliCommandHelp.AttentionUsage);
        var idOrGoal = answerParts[2];
        var clarifications = OpenClarifications(store);
        var globalClarification = ResolveClarificationByExactShortId(
            clarifications, clarifications, idOrGoal,
            $"Id '{idOrGoal}' is ambiguous ({{0}} matches); use a goal-scoped id from `attention show <goal-id>` or a full correlation key.");
        var context = loadContext(idOrGoal, globalClarification);
        var globalHumanRequest = globalClarification is null && context.Kernel.HumanInputRequests.Any(request =>
            request.Id.Value.StartsWith(idOrGoal, StringComparison.OrdinalIgnoreCase));
        if (globalClarification is null && !globalHumanRequest &&
            !context.Kernel.Goals.Any(candidate => candidate.Id.Value.StartsWith(idOrGoal, StringComparison.OrdinalIgnoreCase)))
        {
            var allClarifications = AllClarifications(store);
            globalClarification = ResolveClarificationByExactShortId(
                allClarifications, allClarifications, idOrGoal,
                $"Id '{idOrGoal}' is ambiguous ({{0}} matches); use a goal-scoped id from `attention show <goal-id>` or a full correlation key.");
        }
        var scoped = globalClarification is null && !globalHumanRequest;
        var goal = scoped ? ResolveAttentionGoal(context.Kernel, idOrGoal) : null;
        if (scoped && answerParts.Count < 5)
            throw new ArgumentException(CliCommandHelp.AttentionUsage);

        var id = scoped ? answerParts[3] : idOrGoal;
        var answer = ResolveTextArgument(answerParts, scoped ? 4 : 3,
            CliCommandHelp.AttentionUsage, "--text-file");
        (OperatorAnswerTargetKind Kind, string Id) target;
        var clarification = globalClarification;
        HumanInputRequest? humanRequest = null;

        if (globalHumanRequest)
        {
            humanRequest = OrchestratorEntityResolver.ResolveHumanInputRequest(context.Kernel, id);
            goal = context.Kernel.GetGoal(humanRequest.GoalId);
            target = (OperatorAnswerTargetKind.HumanInput, humanRequest.Id.Value);
        }
        else
        {
            if (scoped)
            {
                var scopedClarifications = AllClarificationsForGoal(store, goal!);
                clarification = TryResolveClarificationByShortId(
                    scopedClarifications, scopedClarifications, id,
                    $"Id '{id}' is ambiguous ({{0}} matches); copy a full id from `attention show {goal!.Id.Value[..8]}` or use a full correlation key.");
                if (clarification is null)
                {
                    var matchesHumanRequest = context.Kernel.HumanInputRequests.Any(request =>
                        request.GoalId == goal!.Id && request.Id.Value.StartsWith(id, StringComparison.OrdinalIgnoreCase));
                    if (!matchesHumanRequest)
                        throw new ArgumentException(
                            $"Clarification id '{id}' was not found for goal '{goal!.Id.Value}'. Run `attention show {goal.Id.Value[..8]}` to list valid identifiers, including human-wait request ids.");
                    humanRequest = OrchestratorEntityResolver.ResolveHumanInputRequest(context.Kernel, goal!.Id, id);
                    target = (OperatorAnswerTargetKind.HumanInput, humanRequest.Id.Value);
                    goto Submit;
                }
            }

            goal ??= context.Kernel.Goals.FirstOrDefault(candidate =>
                string.Equals(candidate.Id.Value, clarification!.GoalId, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"Goal '{clarification!.GoalId}' for clarification '{id}' was not found.");
            target = (OperatorAnswerTargetKind.Clarification, AttentionAnswerMetadata.ResolveClarificationTarget(clarification!, answer, route is not null, verdict));
        }

    Submit:
        AttentionAnswerMetadata.ValidateAnswerMetadata(context, goal!, target, scopeGrant, allListed, humanRequest, amendmentDisposition,
            clarification, criterionOwnerMapping, verdict, route, answer);
        AttentionAnswerMetadata.RequireAmendmentAdmission(context, goal!, humanRequest, amendmentDisposition, scopeGrant is not null || allListed is not null);
        var attribution = CliPersistentStateRunner.ResolveOperatorIntentAttribution(
            parts, CliPersistentStateRunner.OperatorIntentSubmissionSource.Cli);
        var intentId = Guid.NewGuid().ToString("N");
        var payload = new AnswerOperatorIntentPayload(target.Kind, target.Id, goal!.Id.Value, answer, attribution.ActorKind,
            AttentionAnswerMetadata.GetAnswerEvidence(parts), GetFlagValue(parts, "--precedent"), route, cause, amendmentDisposition, scopeGrant, criterionOwnerMapping,
            Verdict: verdict, ScopeGrantAllListed: allListed, SupersedeReason: reason, WorkingDirectory: route is null ? null : context.Workspace.RootDirectory);
        var intent = new OperatorIntentRecord(
            intentId, GetFlagValue(parts, "--idempotency-key") ?? intentId,
            OperatorIntentVerbs.Answer, goal.Id.Value, TaskId: null,
            AttentionAnswerMetadata.SerializeForSubmission(context.Workspace, payload, overrideAuthorHold), [],
            attribution.Actor, attribution.Channel, attribution.AuthenticationAssurance,
            DateTimeOffset.UtcNow, ActorKind: attribution.ActorKind);
        IntentOnlyAttentionRoute.EnqueueAnswer(context.Workspace, intent, goal.Id.Value, emitAgentReadEnvelope, waitSeconds);
        return false;
    }
}
