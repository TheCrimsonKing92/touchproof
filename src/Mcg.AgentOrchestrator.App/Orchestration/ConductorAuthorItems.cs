using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record ConductorAuthorItem(
    OperatorAnswerTargetKind TargetKind, string TargetId, string GoalId,
    string Question, string? ForkKind)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EvidenceBasis { get; init; }

    internal string Identity => ForkKind == ConductorAuthorItems.ProspectiveEvidenceFork
        ? $"{GoalId}:{TargetKind}:{TargetId}:{EvidenceBasis ?? "none:none"}"
        : $"{GoalId}:{TargetKind}:{TargetId}";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthorStandingRulingCoverage? StandingRulingCoverage { get; init; }
}

internal sealed record AuthorStandingRulingCoverage(string CorrelationKey, IReadOnlyList<string> RulingIds);

internal static class ConductorAuthorItems
{
    internal const string ProspectiveEvidenceFork = "prospective-acceptance-evidence";

    internal static IReadOnlyList<ConductorAuthorItem> Detect(
        Goal goal, IReadOnlyList<CollaborationItem> collaborationItems,
        IEnumerable<HumanInputRequest> humanInputRequests,
        IReadOnlyList<Mcg.AgentOrchestrator.Infrastructure.OperatorIntentRecord> intents,
        Func<Goal, string>? prospectiveBasis = null)
    {
        string? basis = null;
        var result = new List<ConductorAuthorItem>();
        foreach (var item in collaborationItems)
        {
            if (!string.Equals(item.GoalId, goal.Id.Value, StringComparison.Ordinal) ||
                !IsAuthorOfferedClarification(item) || HasQueuedHumanAnswer(intents, OperatorAnswerTargetKind.Clarification, item.Id))
                continue;
            result.Add(new ConductorAuthorItem(OperatorAnswerTargetKind.Clarification, item.Id,
                goal.Id.Value, ExtractQuestion(item.Body), ExtractForkKind(item.Body)));
        }
        foreach (var request in humanInputRequests)
        {
            var eligible = request.Kind == HumanWaitKind.ProspectiveAcceptanceEvidence
                ? IsOpenTaskRequest(request, goal) && !IsPipelineEvidence(request) &&
                  !PostLandingOperatorCheck.IsPostLandingCheck(request)
                : IsAuthorOfferedHumanInput(request, goal);
            if (!eligible ||
                HasQueuedHumanAnswer(intents, OperatorAnswerTargetKind.HumanInput, request.Id.Value))
                continue;
            var forkKind = request.Kind switch
            {
                HumanWaitKind.ProspectiveAcceptanceEvidence => ProspectiveEvidenceFork,
                HumanWaitKind.PlannerPrerequisiteEvidence => "planner-prerequisite-evidence",
                _ => "worker-spec-clarification"
            };
            result.Add(new ConductorAuthorItem(OperatorAnswerTargetKind.HumanInput, request.Id.Value,
                goal.Id.Value, request.Question, forkKind)
            {
                EvidenceBasis = forkKind == ProspectiveEvidenceFork
                    ? basis ??= prospectiveBasis?.Invoke(goal) ?? ConductorAuthorProspectiveDeferral.Basis(goal)
                    : null
            });
        }
        return result;
    }

    internal static bool IsAuthorOfferedClarification(CollaborationItem item) =>
        item.Type == CollaborationItemType.Clarification &&
        SpecClarificationKey.IsSpecClarification(item.CorrelationKey) &&
        !CollaborationItemLifecycle.IsTerminal(item.Status) && item.AuthoritativeAnswer is null;

    private static bool IsPipelineEvidence(HumanInputRequest request) =>
        string.Equals(request.PlannerEvidence?.Availability, "post-implementation", StringComparison.OrdinalIgnoreCase) &&
        (request.EvidenceOwner?.ToLowerInvariant() is "developer" or "tester" or "reviewer" or "worker" ||
         GateTestObligation.IsAcceptanceGateOwner(request.EvidenceOwner));

    private static bool IsOpenTaskRequest(HumanInputRequest request, Goal goal) =>
        request.GoalId == goal.Id && request.TaskId is not null &&
        request.StoreReference is null && !request.IsCompleted && request.AuthoritativeAnswer is null;

    internal static bool IsAuthorOfferedHumanInput(HumanInputRequest request, Goal goal) =>
        IsOpenTaskRequest(request, goal) &&
        HumanWaitPolicyDefaults.IsSpecClarificationClass(request.Kind) &&
        goal.Tasks.Any(task => task.Id == request.TaskId && task.Status == WorkTaskStatus.WaitingForHuman);

    private static bool HasQueuedHumanAnswer(
        IReadOnlyList<Mcg.AgentOrchestrator.Infrastructure.OperatorIntentRecord> intents,
        OperatorAnswerTargetKind kind, string targetId) => intents.Any(intent =>
        intent.Verb == OperatorIntentVerbs.Answer && intent.ActorKind == OperatorActorKind.Human &&
        intent.Status is Mcg.AgentOrchestrator.Infrastructure.OperatorIntentStatus.Pending or
            Mcg.AgentOrchestrator.Infrastructure.OperatorIntentStatus.Claimed &&
        AnswerTargets(intent.PayloadJson, kind, targetId));

    private static bool AnswerTargets(string json, OperatorAnswerTargetKind kind, string targetId)
    {
        try
        {
            var payload = System.Text.Json.JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(json,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            return payload?.TargetKind == kind && payload.TargetId == targetId;
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private static string ExtractQuestion(string body)
    {
        var line = body.Split('\n').FirstOrDefault(part => part.TrimStart().StartsWith("Question:", StringComparison.OrdinalIgnoreCase));
        return line is null ? body : line[(line.IndexOf(':') + 1)..].Trim();
    }

    private static string? ExtractForkKind(string body)
    {
        var line = body.Split('\n').FirstOrDefault(part => part.TrimStart().StartsWith("Fork kind:", StringComparison.OrdinalIgnoreCase));
        return line is null ? null : line[(line.IndexOf(':') + 1)..].Trim();
    }
}
