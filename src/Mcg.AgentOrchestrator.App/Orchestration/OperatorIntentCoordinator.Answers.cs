using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal delegate Task<bool> ClarificationAnswerResolver(string correlationKey, string answer, int briefVersion);
internal delegate Task<bool> ClarificationAnswerRecovery(string correlationKey, string answer, int briefVersion);

internal sealed class AnswerApplicationRetryException(string message, Exception innerException)
    : Exception(message, innerException);

internal sealed partial class OperatorIntentCoordinator
{
    private const string VerdictDecisionTemplate = "operator-answer-verdict-v1";
    private const string VerdictGateReferencePrefix = "operator-verdict-gate:";

    internal Func<Goal, string>? ScopeGrantCheckout { get; init; }
    internal Func<BackgroundDispatchRunner> AnswerReconcileRunner { get; init; } =
        () => new BackgroundDispatchRunner { RetryCorrectionConditionOracle = SourceSizeRatchetObligationOracle.Evaluate };
    internal Func<int, bool>? AnswerReconcileIsProcessRunning { get; init; }
    internal Func<int, SpawnProcessIdentity?>? AnswerReconcileReadProcessIdentity { get; init; }

    private void ApplyAnswer(AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent)
    {
        var payload = Deserialize<AnswerOperatorIntentPayload>(intent);
        if (string.IsNullOrWhiteSpace(payload.Text))
            throw new InvalidOperationException("Answer text is empty.");
        if (string.IsNullOrWhiteSpace(payload.TargetId))
            throw new InvalidOperationException("Answer target id is empty.");
        if (!string.Equals(payload.GoalId, intent.GoalId, StringComparison.Ordinal) ||
            !string.Equals(payload.GoalId, goal.Id.Value, StringComparison.Ordinal))
            throw new InvalidOperationException("Answer target belongs to a different goal.");
        if (payload.ActorKind != intent.ActorKind)
            throw new InvalidOperationException("Answer actor kind does not match intent actor kind.");
        if (payload.SupersedeReason is { } supersedeReason)
        {
            if (string.IsNullOrWhiteSpace(supersedeReason))
                throw new InvalidOperationException("--supersede requires a non-empty reason.");
            if (payload.RouteRole is not null || payload.RouteCause is not null || payload.Verdict is not null ||
                payload.AmendmentDisposition is not null || payload.ScopeGrant is not null ||
                payload.ScopeGrantAllListed is not null || payload.AdditionalScopeGrants is not null ||
                payload.CriterionOwnerMapping is not null)
                throw new InvalidOperationException("--supersede cannot be combined with routing, amendments, verdicts, grants or mappings.");
            ApplySupersedeAnswer(kernel, goal, intent, payload, supersedeReason);
            return;
        }
        var allListed = payload.ScopeGrantAllListed;
        var hasScopeGrant = payload.ScopeGrant is not null || allListed is not null;
        CriterionEvidenceObligation? verdictObligation = null;
        if (payload.Verdict is { } verdict)
        {
            var request = payload.TargetKind == OperatorAnswerTargetKind.HumanInput
                ? kernel.HumanInputRequests.FirstOrDefault(item => item.Id.Value == payload.TargetId && item.GoalId == goal.Id)
                : null;
            verdictObligation = OperatorEvidenceWaitAnswerOutcome.RequireVerdictObligation(goal, request, verdict);
            if (payload.RouteRole is not null || payload.AmendmentDisposition is not null ||
                hasScopeGrant || payload.CriterionOwnerMapping is not null || payload.AdditionalScopeGrants is not null)
                throw new InvalidOperationException(OperatorEvidenceWaitAnswerOutcome.VerdictCombinedEditError);
        }
        if (allListed is not null)
        {
            if (intent.Channel == "conductor-author")
                throw new InvalidOperationException("Only operator answers can grant all listed paths.");
            if (payload.ScopeGrant is not null || payload.AdditionalScopeGrants is not null)
                throw new InvalidOperationException("grant-conflict: an all-listed grant cannot carry individual grants.");
        }
        if (payload.ActorKind == OperatorActorKind.Agent && intent.Channel == "conductor-author" &&
            (payload.ScopeGrant is not null || payload.AdditionalScopeGrants is not null ||
                payload.AmendmentDisposition == PlannerBriefAmendmentDisposition.Accept))
        {
            ApplyAuthorGrantAnswer(kernel, goal, intent, payload);
            return;
        }
        if (payload.AdditionalScopeGrants is not null)
            throw new InvalidOperationException("Only Author scope amendments can carry additional scope grants.");
        if (payload.CriterionOwnerMapping is not null && payload.TargetKind != OperatorAnswerTargetKind.Clarification)
            BriefCriterionOwnerEditor.RequireEligibleTarget(goal, correlationKey: null);
        if (payload.ScopeGrant is not null)
            RequireScopeGrantCategory(kernel, goal, payload.TargetKind, payload.TargetId, payload.AmendmentDisposition);
        if (payload.TargetKind == OperatorAnswerTargetKind.HumanInput && kernel.HumanInputRequests.Any(request =>
            request.Id.Value == payload.TargetId && request.GoalId == goal.Id && ConductorConflictIntegration.IsScopeRequirement(request)))
            throw new InvalidOperationException("Use the typed integration-scope command to resolve this requirement.");
        var decisions = _decisions ?? throw new InvalidOperationException("Answer decision store is not configured.");
        TaskSpec? developer = null;
        AdjudicateOperatorIntentPayload? route = null;
        if (payload.RouteRole is not null)
        {
            if (!string.Equals(payload.RouteRole, "developer", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Answer route accepts only developer.");
            developer = goal.Tasks.LastOrDefault(task => task.RequiredRole == AgentRole.Developer)
                ?? throw new KeyNotFoundException($"Developer task was not found for goal '{goal.Id.Value}'.");
            route = new AdjudicateOperatorIntentPayload("route", payload.Text, payload.EvidenceReferences ?? [],
                0, payload.WorkingDirectory ?? string.Empty, payload.RouteCause ?? nameof(RetryCause.ContractClarification));
            var reason = (_adjudication ?? throw new InvalidOperationException("Operator adjudication is not configured."))
                .RouteRejection(goal, developer, intent, route, _utcNow());
            if (reason is not null)
            {
                if (payload.WorkingDirectory is { } baseDirectory &&
                    reason.StartsWith("evidence-reference-unresolved", StringComparison.Ordinal))
                    reason += $" [base-directory: {baseDirectory}]";
                throw new InvalidOperationException(reason);
            }
        }
        var priorDecision = decisions.GetDecisionStateAsync($"answer-{intent.Id}").GetAwaiter().GetResult();
        var targetRequest = payload.TargetKind == OperatorAnswerTargetKind.HumanInput
            ? kernel.HumanInputRequests.FirstOrDefault(candidate =>
                candidate.Id.Value == payload.TargetId && candidate.GoalId == goal.Id)
            : null;
        if (payload.TargetKind == OperatorAnswerTargetKind.HumanInput && targetRequest is null)
            throw new KeyNotFoundException($"Human-input request '{payload.TargetId}' was not found for goal '{goal.Id.Value}'.");
        var allListedPaths = allListed is null ? null : RequireAllListedPaths(goal, targetRequest, payload.AmendmentDisposition);
        RequireSingleGrantCoversListed(goal, targetRequest, payload.AmendmentDisposition, payload.ScopeGrant);
        if (priorDecision?.Receipt is null)
        {
            var hold = targetRequest is { IsCompleted: true } && PlannerBriefAmendmentWaitSpec.IsAmendmentWait(targetRequest)
                ? kernel.GetPlannerBriefAmendmentRevisionPending(goal.Id)
                : null;
            if (PlannerBriefAmendmentWaitSpec.AdmissionRejection(
                targetRequest, goal, hold, payload.AmendmentDisposition, hasScopeGrant) is { } reason &&
                !IsRecoveringRecordedAmendmentAnswer(targetRequest, intent, payload))
                throw new InvalidOperationException(reason);
        }
        var verdictGate = verdictObligation is null
            ? null : ResolveVerdictGateReference(goal, verdictObligation, payload.Verdict!.Value, payload.Text, priorDecision?.Request);
        if (priorDecision?.Receipt is { } priorReceipt)
        {
            string? replayBrief = null;
            if (payload.TargetKind == OperatorAnswerTargetKind.Clarification &&
                (payload.ScopeGrant is not null || payload.CriterionOwnerMapping is not null))
            {
                var clarification = ResolveAnswerClarification(decisions, goal, payload.TargetId);
                if (!CollaborationItemLifecycle.IsTerminal(clarification.Status) ||
                    !string.Equals(clarification.AuthoritativeAnswer?.Text, payload.Text, StringComparison.Ordinal))
                    throw new InvalidOperationException(payload.CriterionOwnerMapping is not null
                        ? "mapping-answer-conflict: the clarification no longer matches this answer."
                        : "grant-answer-conflict: the clarification no longer matches this answer.");
                replayBrief = PrepareClarificationBrief(goal, intent, payload, clarification);
            }
            var replayRequest = targetRequest;
            if (replayRequest?.TaskId is { } replayTaskId && !goal.Tasks.Any(task => task.Id == replayTaskId))
                throw new InvalidOperationException($"Human-input request '{payload.TargetId}' no longer has a waiting task.");
            if (verdictGate is not null && replayRequest is { IsCompleted: true } &&
                !string.Equals(replayRequest.Answer, payload.Text.Trim(), StringComparison.Ordinal))
                throw new InvalidOperationException($"--verdict cannot be applied because human-input request '{payload.TargetId}' has a different answer.");
            if (replayRequest is { Kind: not HumanWaitKind.PlannerBriefAmendment } && payload.ScopeGrant is { } humanGrant)
            {
                if (replayRequest.IsCompleted &&
                    !string.Equals(replayRequest.Answer, payload.Text.Trim(), StringComparison.Ordinal))
                    throw new InvalidOperationException("grant-answer-conflict: the human-input request no longer matches this answer.");
                replayBrief = PrepareScopeGrant(goal, humanGrant);
            }
            var replayApproval = PrepareAnswerIntegrationScope(kernel, goal, intent, payload, replayRequest, decisions,
                priorDecision.Request, recoveringAnswer: true);
            var replayScopeEdit = replayRequest is { IsCompleted: false, Kind: HumanWaitKind.PlannerBriefAmendment }
                ? PrepareScopeGrantEdit(goal, payload.ScopeGrant)
                : null;
            try
            {
                if (replayRequest is { IsCompleted: false } ||
                    payload.AmendmentDisposition == PlannerBriefAmendmentDisposition.Accept)
                    ReconcileExitedPlannerAmendmentRound(kernel, goal, replayRequest, payload.AmendmentDisposition);
                var scopeOnlyApplied = TryApplyScopeOnlyAmendment(kernel, goal, replayRequest, payload, intent.Id,
                    isDecisionReplay: true, preparedEdit: replayScopeEdit, allListedPaths: allListedPaths);
                if (!scopeOnlyApplied && replayRequest is { IsCompleted: false })
                    kernel.SubmitHumanInput(replayRequest.Id, payload.Text,
                        amendmentDisposition: payload.AmendmentDisposition, scopeGrantEdit: replayScopeEdit);
                else if (!scopeOnlyApplied && replayRequest is not null && payload.AmendmentDisposition == PlannerBriefAmendmentDisposition.Accept)
                {
                    if (!TrySupersedeHeldAmendment(kernel, goal, replayRequest, payload) &&
                        replayRequest.AuthoritativeAnswer?.AmendmentDisposition != PlannerBriefAmendmentDisposition.Accept)
                        throw new PlannerBriefAmendmentAcceptRejectedException($"Human-input request '{payload.TargetId}' is already answered.");
                }
                var effect = decisions.TryApplyDecisionEffectAsync(priorDecision.Request.Id,
                    priorReceipt.Id, priorReceipt.Response.ActionRef, null,
                    $"answered {payload.TargetKind}:{payload.TargetId}", _utcNow()).GetAwaiter().GetResult();
                if (!effect.Applied)
                    throw new InvalidOperationException($"Answer decision effect was rejected: {effect.Receipt.Result}");
                if (route is not null) ApplyAnswerRoute(kernel, goal, developer!, intent, route);
                if (replayApproval is not null) ApplyIntegrationScope(kernel, goal, replayApproval);
                RequireIntegrationScopeAfterAnswer(kernel, goal, payload);
                ReviseAnsweredBrief(kernel, goal, intent, payload, replayBrief);
                var replayOutcome = verdictGate is not null
                    ? ApplyAnswerVerdict(kernel, goal, verdictObligation!, payload, verdictGate)
                    : route is null && replayRequest is not null &&
                        string.Equals(replayRequest.Answer, payload.Text.Trim(), StringComparison.Ordinal)
                        ? ApplyEvidenceWaitAnswer(kernel, goal, intent, replayRequest)
                        : null;
                RecordAnswerTimeline(kernel, goal, intent, payload, priorReceipt,
                    route is null ? replayOutcome ?? "applied" : "applied; routed developer");
            }
            catch (Exception ex) when (ex is not PlannerBriefAmendmentAcceptRejectedException)
            {
                throw new AnswerApplicationRetryException("Answer replay could not finish; the intent remains claimed.", ex);
            }
            return;
        }

        ValidateFrozenFactRuling(payload.Text);

        var routeOnly = false;
        string? revisedBrief = null;
        OperatorIntentRecord? scopeApproval = null;
        HumanInputRequest? answeredRequest = null;
        switch (payload.TargetKind)
        {
            case OperatorAnswerTargetKind.Clarification:
                var item = ResolveAnswerClarification(decisions, goal, payload.TargetId);
                revisedBrief = PrepareClarificationBrief(goal, intent, payload, item);
                if (CollaborationItemLifecycle.IsTerminal(item.Status))
                {
                    if (route is not null)
                    {
                        if (payload.CriterionOwnerMapping is not null)
                            throw new InvalidOperationException("mapping-answer-already-recorded: a route-only answer cannot map a criterion.");
                        if (payload.ScopeGrant is not null)
                            throw new InvalidOperationException("grant-answer-already-recorded: a route-only answer cannot grant scope.");
                        routeOnly = true;
                        break;
                    }
                    if (item.ResolvedAt is not { } resolvedAt || resolvedAt < intent.ClaimedAt ||
                        item.AuthoritativeAnswer is not { } authoritativeAnswer ||
                        authoritativeAnswer.BriefVersion is not { } answerBriefVersion ||
                        !string.Equals(authoritativeAnswer.Text, payload.Text, StringComparison.Ordinal))
                        throw new InvalidOperationException($"Clarification '{payload.TargetId}' is already answered — use supersede via attention answer --supersede --reason <text>.");
                    try
                    {
                        if (!(_clarificationAnswerRecovery ?? throw new InvalidOperationException(
                            "Clarification answer recovery is not configured."))
                            (item.CorrelationKey, payload.Text, answerBriefVersion).GetAwaiter().GetResult())
                            throw new InvalidOperationException("Resolved clarification answer could not be recovered.");
                    }
                    catch (Exception ex)
                    {
                        throw new AnswerApplicationRetryException("Clarification recovery could not finish; the intent remains claimed.", ex);
                    }
                    break;
                }
                string? rejection = null;
                try
                {
                    var accepted = (_clarificationAnswers ?? throw new InvalidOperationException(
                        "Clarification answer resolver is not configured."))
                        (item.CorrelationKey, payload.Text, goal.AuthoritativeBrief.Version).GetAwaiter().GetResult();
                    if (!accepted)
                        rejection = DescribeRejectedClarification(decisions, goal, item, payload.Text);
                }
                catch (Exception ex)
                {
                    throw new AnswerApplicationRetryException("Clarification resolution could not finish; the intent remains claimed.", ex);
                }
                if (rejection is not null)
                    throw new InvalidOperationException(rejection);
                break;
            case OperatorAnswerTargetKind.HumanInput:
                var request = targetRequest!;
                if (request.Kind != HumanWaitKind.PlannerBriefAmendment && payload.ScopeGrant is { } humanGrant)
                    revisedBrief = PrepareScopeGrant(goal, humanGrant);
                ReconcileExitedPlannerAmendmentRound(kernel, goal, request, payload.AmendmentDisposition);
                if (!request.IsCompleted && request.TaskId is { } requestTaskId && !goal.Tasks.Any(task => task.Id == requestTaskId))
                    throw new InvalidOperationException($"Human-input request '{payload.TargetId}' no longer has a waiting task.");
                if (TryApplyScopeOnlyAmendment(kernel, goal, request, payload, intent.Id, allListedPaths: allListedPaths))
                    break;
                if (request.IsCompleted)
                {
                    if (TrySupersedeHeldAmendment(kernel, goal, request, payload))
                        break;
                    if (payload.AmendmentDisposition == PlannerBriefAmendmentDisposition.Accept &&
                        request.AuthoritativeAnswer?.AmendmentDisposition != PlannerBriefAmendmentDisposition.Accept)
                        throw new PlannerBriefAmendmentAcceptRejectedException($"Human-input request '{payload.TargetId}' is already answered.");
                    if (route is not null && !hasScopeGrant)
                    {
                        routeOnly = true;
                        break;
                    }
                    if (request.AnsweredAt is not { } answeredAt || answeredAt < intent.ClaimedAt ||
                        !string.Equals(request.Answer, payload.Text.Trim(), StringComparison.Ordinal))
                    {
                        if (route is not null)
                            throw new InvalidOperationException("grant-answer-already-recorded: a route-only answer cannot grant scope.");
                        throw new InvalidOperationException($"Human-input request '{payload.TargetId}' is already answered — use attention answer --supersede --reason <text>.");
                    }
                    scopeApproval = PrepareAnswerIntegrationScope(kernel, goal, intent, payload, request, decisions,
                        priorDecision?.Request, recoveringAnswer: true);
                    answeredRequest = request;
                    break;
                }
                var scopeGrantEdit = request.Kind == HumanWaitKind.PlannerBriefAmendment
                    ? PrepareScopeGrantEdit(goal, payload.ScopeGrant)
                    : null;
                scopeApproval = PrepareAnswerIntegrationScope(kernel, goal, intent, payload, request, decisions, priorDecision?.Request);
                try
                {
                    kernel.SubmitHumanInput(request.Id, payload.Text,
                        amendmentDisposition: payload.AmendmentDisposition, scopeGrantEdit: scopeGrantEdit);
                    answeredRequest = request;
                }
                catch (Exception ex) when (ex is not PlannerBriefAmendmentAcceptRejectedException)
                {
                    throw new AnswerApplicationRetryException("Human-input resolution could not finish; the intent remains claimed.", ex);
                }
                break;
            default:
                throw new InvalidOperationException($"Unsupported answer target kind '{payload.TargetKind}'.");
        }

        try
        {
            var receipt = routeOnly ? null : RecordAnswerDecision(decisions, goal, intent, payload, verdictGate);
            if (route is not null) ApplyAnswerRoute(kernel, goal, developer!, intent, route);
            if (scopeApproval is not null) ApplyIntegrationScope(kernel, goal, scopeApproval);
            RequireIntegrationScopeAfterAnswer(kernel, goal, payload);
            ReviseAnsweredBrief(kernel, goal, intent, payload, revisedBrief);
            var obligationOutcome = verdictGate is not null
                ? ApplyAnswerVerdict(kernel, goal, verdictObligation!, payload, verdictGate)
                : route is null && answeredRequest is not null
                    ? ApplyEvidenceWaitAnswer(kernel, goal, intent, answeredRequest)
                    : null;
            RecordAnswerTimeline(kernel, goal, intent, payload, receipt,
                routeOnly ? "answer-already-recorded; routed developer" :
                route is null ? obligationOutcome ?? "applied" : "applied; routed developer");
        }
        catch (Exception ex)
        {
            throw new AnswerApplicationRetryException("Answer decision could not finish; the intent remains claimed.", ex);
        }
    }

    private string? ApplyEvidenceWaitAnswer(
        AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent, HumanInputRequest request) =>
        OperatorEvidenceWaitAnswerOutcome.RebindAndDescribe(goal, request, TryResolveGoalHead, _orchestratorDirectory,
            mapping => MapCriterionEvidenceWithCarry(kernel, goal, mapping, intent.Actor));

    private EvidenceManifestEntry ResolveVerdictGateReference(
        Goal goal, CriterionEvidenceObligation obligation, OperatorEvidenceVerdict verdict, string answer, DecisionRequest? priorRequest)
    {
        // The decision request is durable before the kernel write. Bind the chosen attempt (including
        // an empty selection) to this answer so replay never consults a changed set of attempts.
        string reference;
        if (priorRequest is not null)
        {
            if (priorRequest.TemplateVersion != VerdictDecisionTemplate ||
                priorRequest.EvidenceManifest.Entries.LastOrDefault() is not { ReceiptId: var recordedReference } ||
                !recordedReference.StartsWith(VerdictGateReferencePrefix, StringComparison.Ordinal))
                throw new InvalidOperationException("--verdict decision is missing its gate selection.");
            reference = recordedReference;
        }
        else
        {
            reference = VerdictGateReferencePrefix +
                OperatorEvidenceWaitAnswerOutcome.ReadLatestPassedAttemptId(_orchestratorDirectory, goal.Id, obligation);
        }

        var binding = System.Text.Json.JsonSerializer.Serialize(new
        {
            Reference = reference, obligation.Id, obligation.ExpectedCandidateSha, obligation.RequiredScope, Verdict = verdict
        });
        var entry = new EvidenceManifestEntry(reference,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding))).ToLowerInvariant());
        if (priorRequest is not null && priorRequest.EvidenceManifest.Entries[^1] != entry)
            throw new InvalidOperationException("--verdict decision no longer matches the evidence obligation.");
        OperatorEvidenceWaitAnswerOutcome.ValidateVerdictReceipt(
            obligation, reference[VerdictGateReferencePrefix.Length..], verdict, answer);
        return entry;
    }

    private static string ApplyAnswerVerdict(AgentOrchestratorKernel kernel, Goal goal,
        CriterionEvidenceObligation obligation, AnswerOperatorIntentPayload payload, EvidenceManifestEntry gate)
    {
        var attemptId = gate.ReceiptId[VerdictGateReferencePrefix.Length..];
        if (attemptId.Length == 0)
        {
            // Verdict answers complete the wait. A later answer revision must not inherit the verdict on replay.
            var answer = kernel.GetHumanInputRequest(new HumanInputRequestId(payload.TargetId)).AnswerHistory.FirstOrDefault();
            if (answer is null || !string.Equals(answer.Text, payload.Text.Trim(), StringComparison.Ordinal))
                throw new InvalidOperationException("The deferred operator verdict no longer matches its original answer.");
            return OperatorEvidenceWaitAnswerOutcome.DescribeDeferred(obligation, payload.Verdict!.Value, answer);
        }

        var recorded = kernel.RecordCriterionEvidence(goal.Id, obligation.Id, obligation.Owner,
            obligation.ExpectedCandidateSha!, attemptId, obligation.RequiredScope,
            payload.Verdict == OperatorEvidenceVerdict.Passed, payload.Text.Trim());
        return OperatorEvidenceWaitAnswerOutcome.DescribeRecorded(recorded, payload.Verdict!.Value);
    }

    private void ApplyAuthorGrantAnswer(AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent,
        AnswerOperatorIntentPayload payload)
    {
        if (intent.Actor != "author" || intent.Channel != "conductor-author")
            throw new InvalidOperationException("An agent scope grant or amendment accept requires the conductor Author.");

        var request = payload.TargetKind == OperatorAnswerTargetKind.HumanInput
            ? kernel.HumanInputRequests.FirstOrDefault(candidate => candidate.Id.Value == payload.TargetId && candidate.GoalId == goal.Id)
            : null;
        var decisions = _decisions ?? throw new InvalidOperationException("Answer decision store is not configured.");
        var grants = payload.ScopeGrant is { } primary
            ? new[] { primary }.Concat(payload.AdditionalScopeGrants ?? []).ToArray() : [];
        var applied = grants.Length != 0 && grants.All(grant => grant is not null &&
            HasAuthorGrantDecision(goal, payload.TargetId, grant.Path, intent.Id));

        if (!applied)
        {
            try
            {
                if (PlannerBriefAmendmentWaitSpec.IsAmendmentWait(request) &&
                    PlannerBriefAmendmentWaitSpec.AdmissionRejection(
                        request, goal, null, payload.AmendmentDisposition, grants.Length > 0) is { } admissionRejection)
                    throw new InvalidOperationException(admissionRejection);
                string? checkout = null;
                var resolveCheckout = ScopeGrantCheckout;
                var candidate = AuthorScopeGrantEligibility.ForRequest(request, goal,
                    resolveCheckout is null ? null : target => checkout = resolveCheckout(target))
                    ?? throw new InvalidOperationException("grant-category-unsupported");
                if (!candidate.Eligible)
                    throw new InvalidOperationException(candidate.Describe());
                if (request!.IsCompleted || request.TaskId is not { } taskId ||
                    !goal.Tasks.Any(task => task.Id == taskId && task.Status == WorkTaskStatus.WaitingForHuman))
                    throw new InvalidOperationException("The request no longer has an open human-input wait.");
                if ((candidate.AcceptsAmendment ? PlannerBriefAmendmentDisposition.Accept : (PlannerBriefAmendmentDisposition?)null) !=
                    payload.AmendmentDisposition || payload.RouteRole is not null || payload.RouteCause is not null ||
                    payload.CriterionOwnerMapping is not null)
                    throw new InvalidOperationException("The answer contains a disposition or effect outside scope-grant authority.");
                var paths = candidate.Paths.DistinctBy(path => path.CanonicalPath, AuthorScopeGrantEligibility.PathComparer).ToArray();
                if (grants.Length != paths.Length || grants.Any(grant =>
                        grant is null || grant.IsNew || grant.Purpose != candidate.Purpose) ||
                    !paths.Select(path => path.CanonicalPath).ToHashSet(AuthorScopeGrantEligibility.PathComparer)
                        .SetEquals(grants.Select(grant => grant.Path)))
                    throw new InvalidOperationException("The structured grants must match every requested file and the request purpose.");

                var evidence = paths.Select(path => path.Citation!).ToArray();
                if (ConductorAuthorOwnerClassCheck.Evaluate(request.Question, payload.Text, evidence,
                    exemptQuestionAuthorityWidening: true) is { } reason)
                    throw new InvalidOperationException(reason);

                var effectiveGrants = paths.Select(path => new OperatorScopeGrant(path.CanonicalPath, candidate.Purpose, IsNew: false)).ToArray();
                var edits = effectiveGrants.Select(grant => BriefScopeGrantEditor.PrepareEdit(goal, grant, checkout!)).ToArray();
                string? Edit(string brief)
                {
                    for (var i = 0; i < edits.Length; i++)
                    {
                        brief = edits[i](brief) ?? throw new InvalidOperationException(
                            $"The granted path `{effectiveGrants[i].Path}` is already declared in Scope.");
                    }
                    return brief;
                }

                (int Index, string Before, string After)? criterion = candidate.CriterionRewrite is { } rewrite
                    ? (request.Amendment!.CriterionIndex, rewrite.Current, rewrite.Proposed)
                    : null;
                if (candidate.AcceptsAmendment)
                {
                    ReconcileExitedPlannerAmendmentRound(kernel, goal, request, payload.AmendmentDisposition);
                    if (candidate.ForkKind == AuthorScopeGrantEligibility.CriterionRewriteFork)
                    {
                        kernel.SubmitHumanInput(request.Id, payload.Text,
                            amendmentDisposition: PlannerBriefAmendmentDisposition.Accept, scopeGrantEdit: Edit);
                    }
                    else if (!PlannerBriefAmendmentAnswer.TryApplyScopeOnlyAnswer(kernel, goal, request, payload.Text, intent.Id,
                            effectiveGrants[0], () => CombineScopeEdits(edits), isDecisionReplay: false,
                            validatedAdditions: candidate.Paths.Select(path => path.RequestedPath).ToArray()))
                        throw new InvalidOperationException("not-scope-only");
                }
                else
                {
                    var revised = Edit(goal.AuthoritativeBrief.Text);
                    ReviseAnsweredBrief(kernel, goal, intent, payload with { ScopeGrant = effectiveGrants[0] }, revised);
                    kernel.SubmitHumanInput(request.Id, payload.Text);
                }
                foreach (var path in paths)
                    RecordAuthorGrantDecision(kernel, goal, intent, payload.TargetId, candidate.Purpose, path, criterion);
            }
            catch (InvalidOperationException ex)
            {
                var reason = $"{AuthorScopeGrantEligibility.Rejection}: {ex.Message}";
                if (request is not null && !request.IsCompleted && !goal.IsTerminal)
                {
                    var hold = new ConductorAuthorOwnerQuestion(goal.Id.Value, payload.TargetKind, payload.TargetId,
                        request.Question, reason, AuthorScopeGrantEligibility.Rejection);
                    kernel.ObserveGoalHold(goal.Id, "author-owner-question", hold.Format(), _utcNow(),
                        TimeSpan.MaxValue, $"author-owner-question:{payload.TargetKind}:{payload.TargetId}");
                    // The normal answer entry point checkpoints rejected adjudications without clearing the hold.
                    throw new OperatorIntentAdjudicationRejectedException(reason);
                }
                throw new InvalidOperationException(reason, ex);
            }
        }

        try
        {
            var prior = decisions.GetDecisionStateAsync($"answer-{intent.Id}").GetAwaiter().GetResult();
            var receipt = prior?.Receipt ?? RecordAnswerDecision(decisions, goal, intent, payload);
            if (prior?.Receipt is not null)
            {
                var effect = decisions.TryApplyDecisionEffectAsync(prior.Request.Id, receipt.Id,
                    receipt.Response.ActionRef, null, $"answered {payload.TargetKind}:{payload.TargetId}", _utcNow())
                    .GetAwaiter().GetResult();
                if (!effect.Applied)
                    throw new InvalidOperationException($"Answer decision effect was rejected: {effect.Receipt.Result}");
            }
            RecordAnswerTimeline(kernel, goal, intent, payload, receipt);
        }
        catch (Exception ex)
        {
            throw new AnswerApplicationRetryException("Author grant decision could not finish; the intent remains claimed.", ex);
        }
    }

    private static bool HasAuthorGrantDecision(Goal goal, string requestId, string path, string? intentId = null) =>
        goal.Timeline.Any(entry => entry.TickOutcome?.Decision is { Action: AuthorScopeGrantEligibility.DecisionAction } decision &&
            decision.Facts.Contains(new PolicyDecisionFact("requestId", requestId)) &&
            decision.Facts.Any(fact => fact.Name == "path" && AuthorScopeGrantEligibility.PathComparer.Equals(fact.Value, path)) &&
            (intentId is null || decision.Facts.Contains(new PolicyDecisionFact("intentId", intentId))));

    private static void RecordAuthorGrantDecision(AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent,
        string requestId, string purpose, AuthorScopeGrantEligibility.Result path,
        (int Index, string Before, string After)? criterion)
    {
        if (HasAuthorGrantDecision(goal, requestId, path.CanonicalPath))
            return;
        var reason = $"Author granted {path.CanonicalPath} for human-input request {requestId}.";
        List<PolicyDecisionFact> facts =
        [
            new("path", path.CanonicalPath), new("requestId", requestId), new("intentId", intent.Id),
            new("origin", "author"), new("purpose", purpose), new("baseRevision", path.BaseRevision),
            new("placement", "exists-at-base"), new("citation", path.Citation!),
            new("citationSource", path.Grounding?.ReceiptId ?? (path.CitationSupplied ? "author-supplied" : "requester")),
            new("denylist", path.DenylistSource), new("denylistMatch", "none"), new("metadata", "clear")
        ];
        if (criterion is { } rewrite)
        {
            facts.Add(new("criterionIndex", rewrite.Index.ToString(CultureInfo.InvariantCulture)));
            facts.Add(new("criterionBefore", rewrite.Before));
            facts.Add(new("criterionAfter", rewrite.After));
        }
        kernel.RecordGoalPolicyDecision(goal.Id, reason, new("scope-grant", goal.Status.ToString(), null,
            new("answer", AuthorScopeGrantEligibility.DecisionAction, 0, path.Citation!, reason, facts)));
    }

    internal static bool IsPlannerBriefAmendmentWithPayload(HumanInputRequest request) =>
        PlannerBriefAmendmentWaitSpec.IsAmendmentWait(request);

    // The request can be persisted before the answer's decision receipt is recorded.
    private static bool IsRecoveringRecordedAmendmentAnswer(
        HumanInputRequest? request, OperatorIntentRecord intent, AnswerOperatorIntentPayload payload) =>
        PlannerBriefAmendmentWaitSpec.IsAmendmentWait(request) &&
        PlannerBriefAmendmentDispositions.IsSupported(payload.AmendmentDisposition) &&
        request!.AuthoritativeAnswer is { Origin: HumanInputAnswerOrigin.Operator } answer &&
        PlannerBriefAmendmentWaitSpec.Project(request, null) is
            PlannerBriefAmendmentWaitState.Accepted or PlannerBriefAmendmentWaitState.Declined &&
        intent.ClaimedAt is { } claimedAt && answer.AnsweredAt >= claimedAt &&
        answer.AmendmentDisposition == payload.AmendmentDisposition &&
        (payload.ScopeGrantAllListed is not null
            ? PlannerBriefAmendmentAnswer.HasScopeGrantAnswer(request, intent.Id)
            : string.Equals(answer.Text, payload.Text.Trim(), StringComparison.Ordinal));

    internal static void RequireScopeGrantCategory(
        AgentOrchestratorKernel kernel, Goal goal, OperatorAnswerTargetKind kind, string targetId,
        PlannerBriefAmendmentDisposition? amendmentDisposition)
    {
        if (kind == OperatorAnswerTargetKind.Clarification) return;
        var request = kind == OperatorAnswerTargetKind.HumanInput
            ? kernel.HumanInputRequests.FirstOrDefault(candidate => candidate.Id.Value == targetId && candidate.GoalId == goal.Id)
            : null;
        if (request is { Kind: not HumanWaitKind.PlannerBriefAmendment })
            return;
        if (request is { Kind: HumanWaitKind.PlannerBriefAmendment, Amendment: not null } &&
            amendmentDisposition == PlannerBriefAmendmentDisposition.Accept)
            return;
        var category = kind == OperatorAnswerTargetKind.HumanInput
            ? request?.Kind == HumanWaitKind.PlannerBriefAmendment ? "Planner amendment" : "human-input"
            : kind.ToString();
        throw new InvalidOperationException($"grant-category-unsupported: {category} answers cannot grant scope.");
    }

    internal static string[] RequireAllListedPaths(Goal goal, HumanInputRequest? request,
        PlannerBriefAmendmentDisposition? disposition)
    {
        if (request is not { Kind: HumanWaitKind.PlannerBriefAmendment, Amendment: { } amendment } ||
            disposition != PlannerBriefAmendmentDisposition.Accept)
            throw new InvalidOperationException("grant-all-listed-ineligible: --grant-all-listed requires a Planner amendment accepted with --amendment accept.");
        if (PlannerBriefAmendmentBriefEditor.GetScopeOnlyAdditions(amendment) is not { Length: > 0 } paths)
            throw new InvalidOperationException("grant-all-listed-ineligible: the amendment lists no Scope-only additions.");
        if (PlannerBriefAmendmentAnswer.HasRemainingScopeGrants(goal, request))
            throw new InvalidOperationException("grant-all-listed-ineligible: the amendment has already been partly granted.");
        return paths;
    }

    internal static void RequireSingleGrantCoversListed(Goal goal, HumanInputRequest? request,
        PlannerBriefAmendmentDisposition? disposition, OperatorScopeGrant? grant)
    {
        if (grant is null || disposition != PlannerBriefAmendmentDisposition.Accept ||
            request is not { Kind: HumanWaitKind.PlannerBriefAmendment, Amendment: { } amendment } ||
            PlannerBriefAmendmentBriefEditor.GetScopeOnlyAdditions(amendment) is not { Length: > 1 } listed ||
            PlannerBriefAmendmentAnswer.HasGrantedScopePaths(goal, request, listed))
            return;

        var path = PlannerBriefAmendmentBriefEditor.NormalizeScopePath(grant.Path);
        var covered = PlannerScopeGrantRecordCheck.ReadDeclaredPaths(goal.AuthoritativeBrief.Text)
            .ToHashSet(PlannerBriefAmendmentBriefEditor.ScopePathComparer);
        covered.Add(path);
        var uncovered = listed.Where(candidate => !covered.Contains(candidate)).ToArray();
        if (uncovered.Length == 0)
            return;
        throw new InvalidOperationException(
            $"grant-listed-incomplete: The single grant leaves these listed Scope additions uncovered: " +
            $"{PlannerBriefAmendmentBriefEditor.DescribePaths(uncovered)}. Use --grant-all-listed --grant-purpose <text>.");
    }

    private static CollaborationItem ResolveAnswerClarification(ICollaborationItemStore decisions, Goal goal, string targetId)
    {
        var item = decisions.ListAsync(goal.Id.Value).GetAwaiter().GetResult()
            .FirstOrDefault(candidate => candidate.Id == targetId);
        return item is not null && SpecClarificationKey.IsSpecClarification(item.CorrelationKey)
            ? item
            : throw new KeyNotFoundException($"Clarification '{targetId}' was not found for goal '{goal.Id.Value}'.");
    }

    private static string DescribeRejectedClarification(ICollaborationItemStore decisions, Goal goal,
        CollaborationItem item, string answer)
    {
        var status = decisions.FindItemStatusAsync(goal.Id.Value, item.Id).GetAwaiter().GetResult();
        if (status is null || CollaborationItemLifecycle.IsTerminal(status.Value))
            return $"clarification-not-open: Clarification '{item.Id}' is no longer open (status: {status?.ToString() ?? "missing"}).";

        var spec = goal.RefinedSpec;
        var question = spec?.OpenQuestions.FirstOrDefault(candidate => candidate.Id == item.CorrelationKey);
        if (question is not null && !GoalRefinementService.CanResolveDeclaredOwnershipQuestion(goal, question))
            return $"ownership-question-unresolvable: Clarification '{item.Id}' is an ownership question that is not yet resolvable.";

        if ((FeasibilityAnswerForm.IsFeasibilityClarification(item) ||
             string.Equals(question?.ForkKind, AcceptanceCriterionFeasibility.ForkKind, StringComparison.OrdinalIgnoreCase)) &&
            !AcceptanceCriterionFeasibility.TryParseDisposition(answer, out _))
        {
            return FeasibilityDispositionMissing(item.Id);
        }

        if (spec is not null && question is null)
            return $"clarification-not-open: Clarification '{item.Id}' is no longer open in the current specification.";

        return $"clarification-resolution-refused: The resolver returned false for open clarification '{item.Id}' (status: {status}).";
    }

    private static string FeasibilityDispositionMissing(string itemId) =>
        $"feasibility-disposition-missing: Clarification '{itemId}' requires one of these answer forms: {FeasibilityAnswerForm.Text}";

    private string? PrepareScopeGrant(Goal goal, OperatorScopeGrant grant) =>
        PrepareScopeGrantEdit(goal, grant)?.Invoke(goal.AuthoritativeBrief.Text);

    private OperatorScopeGrantBriefEdit? PrepareScopeGrantEdit(Goal goal, OperatorScopeGrant? grant)
    {
        if (grant is null) return null;
        var checkout = ScopeGrantCheckout?.Invoke(goal)
            ?? throw new InvalidOperationException("grant-checkout-unavailable: the goal checkout is not configured.");
        return BriefScopeGrantEditor.PrepareEdit(goal, grant, checkout);
    }

    internal static OperatorScopeGrantBriefEdit PrepareAllListedEdit(Goal goal, PlannerBriefAmendmentPayload amendment,
        OperatorScopeGrantAllListed allListed, string checkout)
    {
        var edits = PlannerBriefAmendmentBriefEditor.GetScopeOnlyEntries(amendment)!
            .Select(path => BriefScopeGrantEditor.PrepareEdit(goal, new OperatorScopeGrant(path, allListed.Purpose, IsNew: false), checkout))
            .ToArray();
        return CombineScopeEdits(edits);
    }

    private static OperatorScopeGrantBriefEdit CombineScopeEdits(OperatorScopeGrantBriefEdit[] edits)
    {
        return brief =>
        {
            var revised = brief;
            foreach (var edit in edits)
                revised = edit(revised) ?? revised;
            return revised == brief ? null : revised;
        };
    }

    private bool TryApplyScopeOnlyAmendment(AgentOrchestratorKernel kernel, Goal goal, HumanInputRequest? request,
        AnswerOperatorIntentPayload payload, string intentId, bool isDecisionReplay = false,
        OperatorScopeGrantBriefEdit? preparedEdit = null, string[]? allListedPaths = null)
    {
        if (request?.Amendment is null || payload.AmendmentDisposition != PlannerBriefAmendmentDisposition.Accept)
            return false;
        try
        {
            if (payload.ScopeGrantAllListed is { } allListed)
            {
                var paths = allListedPaths ?? throw new PlannerBriefAmendmentAcceptRejectedException(
                    "The all-listed grant has no validated amendment paths.");
                var first = new OperatorScopeGrant(paths[0], allListed.Purpose, IsNew: false);
                if (!PlannerBriefAmendmentAnswer.TryApplyScopeOnlyAnswer(kernel, goal, request, payload.Text, intentId, first,
                    () => PrepareAllListedEdit(goal, request.Amendment, allListed, ScopeGrantCheckout?.Invoke(goal)
                        ?? throw new InvalidOperationException("grant-checkout-unavailable: the goal checkout is not configured.")),
                    isDecisionReplay, validatedAdditions: paths, bindBriefToIntent: true))
                    throw new PlannerBriefAmendmentAcceptRejectedException($"Human-input request '{payload.TargetId}' is already answered.");
                return true;
            }
            if (payload.ScopeGrant is not { } grant)
                return false;
            return PlannerBriefAmendmentAnswer.TryApplyScopeOnlyAnswer(kernel, goal, request, payload.Text, intentId, grant,
                () => preparedEdit ?? PrepareScopeGrantEdit(goal, grant)!, isDecisionReplay);
        }
        catch (Exception ex) when (ex is not PlannerBriefAmendmentAcceptRejectedException)
        {
            throw new AnswerApplicationRetryException("Human-input resolution could not finish; the intent remains claimed.", ex);
        }
    }

    private string? PrepareClarificationBrief(Goal goal, OperatorIntentRecord intent,
        AnswerOperatorIntentPayload payload, CollaborationItem clarification)
    {
        if (payload.CriterionOwnerMapping is not { } mapping)
            return payload.ScopeGrant is { } grant ? PrepareScopeGrant(goal, grant) : null;

        var reason = AnswerBriefRevisionReason(intent, payload);
        if (goal.BriefVersions.Any(version => version.Reason == reason))
            return null;

        BriefCriterionOwnerEditor.RequireEligibleTarget(goal, clarification.CorrelationKey);
        var mappedBrief = BriefCriterionOwnerEditor.Apply(goal, mapping);
        return PrepareScopeGrantEdit(goal, payload.ScopeGrant)?.Invoke(mappedBrief) ?? mappedBrief;
    }

    private static string? AnswerBriefRevisionReason(OperatorIntentRecord intent, AnswerOperatorIntentPayload payload)
    {
        var grantReason = payload.ScopeGrant is { } grant ? GrantRevisionReason(payload, grant) : null;
        if (payload.CriterionOwnerMapping is not { } mapping)
            return grantReason;

        var mappingReason =
            $"Criterion owner mapping from answer {intent.Id} on clarification {payload.TargetId}: criterion {mapping.CriterionNumber} -> {mapping.Owner}";
        return grantReason is null ? mappingReason : $"{mappingReason}; {grantReason}";
    }

    private static string GrantRevisionReason(AnswerOperatorIntentPayload payload, OperatorScopeGrant grant)
    {
        var target = payload.TargetKind == OperatorAnswerTargetKind.Clarification ? "clarification" : "human-input request";
        return $"Scope grant from {target} {payload.TargetId} for {grant.Purpose?.Trim()}";
    }

    private static void ReviseAnsweredBrief(AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent,
        AnswerOperatorIntentPayload payload, string? revisedBrief)
    {
        if (revisedBrief is null)
            return;

        var reason = AnswerBriefRevisionReason(intent, payload);
        if (payload.CriterionOwnerMapping is not null)
            kernel.ReviseGoalBriefForCriterionOwnerMapping(goal.Id, revisedBrief, reason!);
        else
            kernel.ReviseGoalBrief(goal.Id, revisedBrief, reason);
    }

    private void ReconcileExitedPlannerAmendmentRound(
        AgentOrchestratorKernel kernel, Goal goal, HumanInputRequest? request,
        PlannerBriefAmendmentDisposition? disposition)
    {
        if (request is not { Kind: HumanWaitKind.PlannerBriefAmendment, TaskId: { } taskId } ||
            (request.IsCompleted && (disposition is null || request.AmendmentReplanRouted ||
                request.AuthoritativeAnswer?.AmendmentDisposition == disposition)) ||
            goal.Tasks.FirstOrDefault(task => task.Id == taskId) is not
                { RequiredRole: AgentRole.Planner, LastProcess.IsRunning: true } planner)
            return;

        try
        {
            StaleDispatchProcessReconciler.TryReconcileTask(kernel, AnswerReconcileRunner(), goal, planner,
                new HashSet<WorkTaskStatus> { planner.Status },
                AnswerReconcileIsProcessRunning, AnswerReconcileReadProcessIdentity);
        }
        catch (Exception ex)
        {
            throw new AnswerApplicationRetryException("Planner dispatch reconciliation could not finish. The answer intent remains claimed.", ex);
        }
    }

    private static bool HasFrozenFactHeader(string text) =>
        text.ReplaceLineEndings("\n").Trim().Split('\n')[0].Trim() == FrozenFactRuling.Header;

    private static void ValidateFrozenFactRuling(string text)
    {
        if (HasFrozenFactHeader(text) && FrozenFactRuling.TryParse(text) is null)
            throw new InvalidOperationException("frozen-fact-ruling-malformed: answer must contain every structured ruling field.");
    }

    private void ApplySupersedeAnswer(AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent,
        AnswerOperatorIntentPayload payload, string reason)
    {
        var decisions = _decisions ?? throw new InvalidOperationException("Answer decision store is not configured.");
        ValidateFrozenFactRuling(payload.Text);
        var text = $"{payload.Text.Trim()}\n\nSupersede reason (operator intent {intent.Id}):\n{reason.Trim()}";
        var prior = decisions.GetDecisionStateAsync($"answer-{intent.Id}").GetAwaiter().GetResult();
        // The collaboration store and the kernel checkpoint can survive a crash independently.
        // Check the stored replacement even when a decision receipt already exists.
        switch (payload.TargetKind)
        {
            case OperatorAnswerTargetKind.Clarification:
                var item = ResolveAnswerClarification(decisions, goal, payload.TargetId);
                if (!CollaborationItemLifecycle.IsTerminal(item.Status) || item.AuthoritativeAnswer is not { } answer)
                    throw new InvalidOperationException("The clarification has no answer to supersede.");
                var question = goal.RefinedSpec?.OpenQuestions.FirstOrDefault(candidate => candidate.Id == item.CorrelationKey);
                if (HasFrozenFactHeader(payload.Text) || HasFrozenFactHeader(answer.Text))
                    throw new InvalidOperationException("Frozen-fact rulings cannot use --supersede.");
                var isFeasibility = FeasibilityAnswerForm.IsFeasibilityClarification(item) ||
                    string.Equals(question?.ForkKind, AcceptanceCriterionFeasibility.ForkKind, StringComparison.OrdinalIgnoreCase);
                if (isFeasibility)
                {
                    text = payload.Text.Trim();
                    if (!AcceptanceCriterionFeasibility.TryParseDisposition(text, out _))
                        throw new InvalidOperationException(FeasibilityDispositionMissing(item.Id));
                }
                // An original disposition can already have the same text as the replacement.
                if (answer.Text != text || (isFeasibility && answer.SupersedeReason is null))
                {
                    var store = decisions as CollaborationItemStore
                        ?? throw new InvalidOperationException("Clarification supersede requires a collaboration item store.");
                    store.SupersedeClarificationAsync(goal.Id.Value, item.Id, text, HumanInputAnswerOrigin.Operator,
                        goal.AuthoritativeBrief.Version, supersedeReason: isFeasibility ? reason.Trim() : null).GetAwaiter().GetResult();
                }
                break;
            case OperatorAnswerTargetKind.HumanInput:
                var request = kernel.HumanInputRequests.FirstOrDefault(candidate =>
                    candidate.Id.Value == payload.TargetId && candidate.GoalId == goal.Id);
                if (request is not { IsCompleted: true, AuthoritativeAnswer: { } previous })
                    throw new InvalidOperationException("The human-input request has no answer to supersede.");
                if (ConductorConflictIntegration.IsScopeRequirement(request) || PlannerBriefAmendmentWaitSpec.IsAmendmentWait(request))
                    throw new InvalidOperationException("This request requires a typed disposition and cannot use --supersede.");
                if (HasFrozenFactHeader(payload.Text) || HasFrozenFactHeader(previous.Text))
                    throw new InvalidOperationException("Frozen-fact rulings cannot use --supersede.");
                if (previous.Text != text)
                    kernel.SupersedeHumanInput(goal.Id, request.Id, text, HumanInputAnswerOrigin.Operator);
                break;
            default:
                throw new InvalidOperationException("Unsupported --supersede target.");
        }

        try
        {
            var receipt = prior?.Receipt;
            if (receipt is null)
                receipt = RecordAnswerDecision(decisions, goal, intent, payload with { Text = text });
            else
            {
                var effect = decisions.TryApplyDecisionEffectAsync(prior!.Request.Id, receipt.Id,
                    receipt.Response.ActionRef, null, $"answered {payload.TargetKind}:{payload.TargetId}", _utcNow())
                    .GetAwaiter().GetResult();
                if (!effect.Applied)
                    throw new InvalidOperationException($"Answer decision effect was rejected: {effect.Receipt.Result}");
            }
            RecordAnswerTimeline(kernel, goal, intent, payload, receipt, "applied; superseded");
        }
        catch (Exception ex)
        {
            throw new AnswerApplicationRetryException("Supersede bookkeeping could not finish; the intent remains claimed.", ex);
        }
    }

    private bool TrySupersedeHeldAmendment(
        AgentOrchestratorKernel kernel, Goal goal, HumanInputRequest request, AnswerOperatorIntentPayload payload)
    {
        if (payload.AmendmentDisposition is null ||
            request.AuthoritativeAnswer?.AmendmentDisposition == payload.AmendmentDisposition ||
            kernel.GetPlannerBriefAmendmentRevisionPending(request.GoalId)?.RequestId != request.Id)
            return false;

        OperatorScopeGrantBriefEdit? scopeGrantEdit;
        try
        {
            scopeGrantEdit = PrepareScopeGrantEdit(goal, payload.ScopeGrant);
        }
        catch (InvalidOperationException ex)
        {
            throw new PlannerBriefAmendmentAcceptRejectedException(ex.Message, ex);
        }
        kernel.SupersedeHumanInput(request.GoalId, request.Id, payload.Text, HumanInputAnswerOrigin.Operator,
            payload.AmendmentDisposition, scopeGrantEdit);
        return true;
    }

    private void ApplyAnswerRoute(AgentOrchestratorKernel kernel, Goal goal, TaskSpec developer,
        OperatorIntentRecord intent, AdjudicateOperatorIntentPayload route)
    {
        _adjudication!.Apply(kernel, goal, developer, intent, route, _utcNow(), recordTimeline: false);
    }

    private static string AnswerOutcome(Goal goal, OperatorIntentRecord intent)
    {
        if (intent.Verb != OperatorIntentVerbs.Answer) return string.Empty;
        var outcome = goal.Timeline.FirstOrDefault(entry => entry.OperatorIntentApplied?.IntentId == intent.Id)
            ?.OperatorIntentApplied?.Outcome;
        return outcome is null or "applied" ? string.Empty : " " + outcome;
    }

    private static void RecordAnswerTimeline(
        AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent,
        AnswerOperatorIntentPayload payload, DecisionReceipt? receipt, string outcome = "applied")
    {
        using var body = JsonDocument.Parse(intent.PayloadJson);
        var audit = body.RootElement.TryGetProperty("overrideAuthorHold", out var flag) && flag.ValueKind == JsonValueKind.True
            ? " override-author-hold=true" : "";
        if (body.RootElement.TryGetProperty("authorHoldUnknown", out var failure) && failure.ValueKind == JsonValueKind.String)
            audit += $" author-hold-unknown={failure.GetString()}";
        kernel.RecordOperatorIntentApplied(goal.Id, intent.Id, intent.Verb, null, intent.Actor, intent.Channel,
            intent.AuthenticationAssurance,
            $"{BuildApplicationMarker(intent)} verb=answer target={payload.TargetKind}:{payload.TargetId}{audit}",
            intent.ActorKind, decisionId: receipt?.Id, outcome: outcome);
    }

    private DecisionReceipt RecordAnswerDecision(
        ICollaborationItemStore decisions, Goal goal, OperatorIntentRecord intent, AnswerOperatorIntentPayload payload,
        EvidenceManifestEntry? verdictGate = null)
    {
        var now = _utcNow();
        var request = RaiseAnswerDecisionRequest(decisions, goal, intent, payload, now, verdictGate);
        if (verdictGate is not null && request.EvidenceManifest.Entries.LastOrDefault() != verdictGate)
            throw new InvalidOperationException("--verdict gate selection changed while applying the answer.");
        var action = new DecisionActionRef($"answer.{intent.Id}");
        var receipt = decisions.RecordDecisionAsync(request.Id,
            OperatorActorIdentity.Format(intent.Actor, intent.ActorKind), intent.Channel,
            OperatorIntentAdjudication.ResolveAuthorizationTier(intent.AuthenticationAssurance), null,
            new DecisionResponse(action, payload.Text.Trim(), DecisionReuseScope.ThisOccurrence, false),
            now, DecisionReversibility.ReversibleWithCost,
            string.IsNullOrWhiteSpace(payload.Precedent) ? null : payload.Precedent.Trim()).GetAwaiter().GetResult();
        var effect = decisions.TryApplyDecisionEffectAsync(request.Id, receipt.Id, action, null,
            $"answered {payload.TargetKind}:{payload.TargetId}", now).GetAwaiter().GetResult();
        if (!effect.Applied)
            throw new InvalidOperationException($"Answer decision effect was rejected: {effect.Receipt.Result}");
        return receipt;
    }

    private DecisionRequest RaiseAnswerDecisionRequest(
        ICollaborationItemStore decisions, Goal goal, OperatorIntentRecord intent, AnswerOperatorIntentPayload payload,
        DateTimeOffset now, EvidenceManifestEntry? verdictGate = null, EvidenceManifestEntry? scopeRound = null)
    {
        var evidence = (payload.EvidenceReferences ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .Select(value => new EvidenceManifestEntry(value,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()))
            .ToList();
        if ((verdictGate ?? scopeRound) is { } selection)
            evidence.Add(selection);
        var template = scopeRound is not null ? AnswerScopeDecisionTemplate :
            verdictGate is not null ? VerdictDecisionTemplate : "operator-answer-v1";
        return decisions.RaiseDecisionRequestAsync(new DecisionRequest(
            $"answer-{intent.Id}", DecisionRequestKind.General, goal.Id.Value,
            $"Answer {payload.TargetKind} {payload.TargetId}", payload.Text.Trim(), template,
            EvidenceManifest.Create(evidence), now.AddHours(24), DecisionDefaultDisposition.NoAction,
            new DecisionBlockingImpact("The answer remains open until the conductor applies it.", []),
            [DecisionReuseScope.ThisOccurrence],
            [new DecisionAllowedAction(new DecisionActionRef($"answer.{intent.Id}"), "answer", DecisionActionKind.Clarify,
                AuthorizationTier.Answer, now.AddHours(24), null)], now)).GetAwaiter().GetResult();
    }

    // A claimed retry can be waiting for this answer. Claim answers by verb so it cannot hide them.
    private bool TryApplyQueuedAnswer(
        AgentOrchestratorKernel kernel, Goal goal, List<string> lines, out bool mutated,
        IReadOnlySet<string>? intentIds = null)
    {
        mutated = false;
        var answer = (intentIds is null
            ? _store.ClaimNextByVerbAsync(goal.Id.Value, OperatorIntentVerbs.Answer, ClaimOwner)
            : _store.ClaimNextInBatchAsync(goal.Id.Value, ClaimOwner, intentIds, verb: OperatorIntentVerbs.Answer))
            .GetAwaiter().GetResult();
        if (answer is null) return false;
        if (goal.Timeline.Any(item => item.OperatorIntentApplied?.IntentId == answer.Id))
        {
            _store.CompleteAsync(answer.Id, ClaimOwner, OperatorIntentStatus.Applied,
                $"Applied; recovered durable answer intent {answer.Id}." + AnswerOutcome(goal, answer), _utcNow()).GetAwaiter().GetResult();
            lines.Add($"OPERATOR_INTENT id={answer.Id} verb=answer goal={goal.Id.Value[..8]} result=applied-recovered");
            return true;
        }
        try
        {
            ApplyAnswer(kernel, goal, answer);
            AddPendingCompletion(goal.Id.Value, answer.Id, $"Applied answer to goal {goal.Id.Value[..8]}." + AnswerOutcome(goal, answer));
            lines.Add($"OPERATOR_INTENT id={answer.Id} verb=answer goal={goal.Id.Value[..8]} result=applied-pending-commit");
            mutated = true;
        }
        catch (AnswerApplicationRetryException ex)
        {
            mutated = true;
            lines.Add($"OPERATOR_INTENT id={answer.Id} verb=answer goal={goal.Id.Value[..8]} result=retryable reason={Sanitize(ex.Message)}");
        }
        catch (Exception ex)
        {
            if (ex is OperatorIntentAdjudicationRejectedException)
                mutated = true;
            _store.CompleteAsync(answer.Id, ClaimOwner, OperatorIntentStatus.Rejected,
                $"Rejected answer: {Sanitize(ex.Message)}", _utcNow()).GetAwaiter().GetResult();
            lines.Add($"OPERATOR_INTENT id={answer.Id} verb=answer goal={goal.Id.Value[..8]} result=rejected reason={Sanitize(ex.Message)}");
        }
        return true;
    }
}
