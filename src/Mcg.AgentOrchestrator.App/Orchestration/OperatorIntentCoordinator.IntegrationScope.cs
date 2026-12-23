using System.Security.Cryptography;
using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class OperatorIntentCoordinator
{
    private const string AnswerScopeDecisionTemplate = "operator-answer-integration-scope-v1";
    private const string AnswerScopeRoundReference = "integration-round:";

    internal Func<AgentOrchestratorKernel, ConductorConflictIntegration>? IntegrationScopeOwner { get; init; }

    private void ApplyIntegrationScope(AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent) =>
        (IntegrationScopeOwner ?? throw new InvalidOperationException("Integration scope owner is not configured."))(kernel)
            .ApplyScope(goal, intent);

    private OperatorIntentRecord? PrepareAnswerIntegrationScope(
        AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord answer, AnswerOperatorIntentPayload payload,
        HumanInputRequest? target, ICollaborationItemStore decisions, DecisionRequest? priorRequest, bool recoveringAnswer = false)
    {
        if (target is not { Kind: not HumanWaitKind.PlannerBriefAmendment, TaskId: { } taskId } ||
            payload.ScopeGrant is not { } grant || IntegrationScopeOwner?.Invoke(kernel) is not { } owner)
            return null;

        // PrepareScopeGrant has already checked the path. Use the same relative spelling in the scope intent.
        var path = string.Join('/', grant.Path.Trim().Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != "."));
        string reference;
        if (priorRequest is null)
        {
            if (recoveringAnswer) return null;
            var round = owner.SelectAnswerScopeRound(goal, taskId, path);
            reference = round is { } selected
                ? $"{AnswerScopeRoundReference}{selected.RoundId}:{selected.OriginalHead}:{selected.MainSha}"
                : AnswerScopeRoundReference;
        }
        else
        {
            if (priorRequest.TemplateVersion != AnswerScopeDecisionTemplate) return null;
            reference = priorRequest.EvidenceManifest.Entries.Last().ReceiptId;
        }

        OperatorIntentRecord? approval = null;
        var canApplyApproval = false;
        if (reference != AnswerScopeRoundReference)
        {
            var parts = reference.Split(':');
            if (!reference.StartsWith(AnswerScopeRoundReference, StringComparison.Ordinal) || parts.Length != 4)
                throw new InvalidOperationException("Answer integration scope round binding is invalid.");
            var request = new IntegrationScopeAuthorization(goal.Id.Value, parts[1], parts[2], parts[3],
                IntegrationScopeAction.Approve, [path], $"Structured scope grant from answer {answer.Id}");
            (approval, canApplyApproval) = owner.PrepareAnswerScopeApproval(goal, answer, request, recoveringAnswer);
        }

        // Bind even the absence of a qualifying round before answering. A retry can only use this selection.
        var binding = new EvidenceManifestEntry(reference,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(approval?.PayloadJson ?? reference))).ToLowerInvariant());
        var recorded = priorRequest ?? RaiseAnswerDecisionRequest(decisions, goal, answer, payload, _utcNow(), scopeRound: binding);
        if (recorded.TemplateVersion != AnswerScopeDecisionTemplate ||
            recorded.EvidenceManifest.Entries.LastOrDefault() != binding)
            throw new InvalidOperationException("Answer integration scope round binding changed while applying the answer.");
        return canApplyApproval ? approval : null;
    }

    private void RequireIntegrationScopeAfterAnswer(AgentOrchestratorKernel kernel, Goal goal,
        AnswerOperatorIntentPayload payload)
    {
        var taskId = payload.RouteRole is not null
            ? goal.Tasks.LastOrDefault(item => item.RequiredRole == AgentRole.Developer)?.Id.Value
            : payload.TargetKind == OperatorAnswerTargetKind.HumanInput
                ? kernel.HumanInputRequests.FirstOrDefault(item => item.Id.Value == payload.TargetId && item.GoalId == goal.Id)?.TaskId?.Value
                : null;
        IntegrationScopeOwner?.Invoke(kernel).RequireScopeAfterAnswer(goal, taskId);
    }
}
