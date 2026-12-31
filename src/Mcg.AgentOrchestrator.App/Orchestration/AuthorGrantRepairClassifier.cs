using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.App.Orchestration.AuthorScopeGrantEligibility;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorGrantRepairClassifier
{
    internal sealed record Classification(IReadOnlyList<Reason> Repairable, bool AllRepairable);

    internal static Classification Classify(Candidate candidate)
    {
        var reasons = candidate.Paths.SelectMany(path => path.Reasons).ToArray();
        var repairable = reasons.Where(IsRepairable).ToArray();
        return new(repairable, candidate.ForkKind == AmendmentFork && candidate.RejectionReason is null &&
            reasons.Length > 0 && reasons.Length == repairable.Length);
    }

    private static bool IsRepairable(Reason reason) => reason.Code switch
    {
        ReasonCode.MissingCitation or ReasonCode.NewFileUncited or ReasonCode.MissingNotPermitted or ReasonCode.CeilingRaise =>
            reason.Path.Contains('/'),
        ReasonCode.InvalidOrOutsideRepository => reason.OutsidePath is not null,
        ReasonCode.Denylisted or ReasonCode.ProtectedMetadata or ReasonCode.RepositoryUnavailable => false,
        _ => false
    };

    // The typed decline is persisted and forwarded verbatim on replan. Keep the reported
    // path for the Planner and the resolved identity for equivalent outside spellings.
    private sealed record Defect(string Code, string Path, string Detail, string? OutsidePath)
    {
        internal bool Matches(Reason reason) => Code == reason.Code.ToString() &&
            PathComparer.Equals(OutsidePath ?? Path, reason.OutsidePath ?? reason.Path);
    }

    private static string Header(HumanInputRequest request) =>
        $"author-grant-repair: revise scope and resubmit (request {request.Id.Value})";

    internal static string Decline(HumanInputRequest request, IReadOnlyList<Reason> reasons) =>
        Header(request) + "\n" + JsonSerializer.Serialize(reasons.Select(reason =>
            new Defect(reason.Code.ToString(), reason.Path, reason.Detail, reason.OutsidePath)));

    internal static string? Recurrence(IEnumerable<HumanInputRequest> requests, HumanInputRequest current,
        IReadOnlyList<Reason> reasons)
    {
        var prior = requests.Where(request => request.GoalId == current.GoalId && request.TaskId == current.TaskId &&
                request.Kind == HumanWaitKind.PlannerBriefAmendment && request.Id != current.Id &&
                request.IsCompleted && request.RequestedAt <= current.RequestedAt)
            .OrderByDescending(request => request.RequestedAt).ThenByDescending(request => request.AnsweredAt);
        var attempts = new List<string>();
        foreach (var request in prior)
        {
            if (request.Amendment?.RequestedBriefVersion != current.Amendment?.RequestedBriefVersion ||
                request.AnswerHistory.Count != 1 ||
                request.AuthoritativeAnswer is not { AmendmentDisposition: PlannerBriefAmendmentDisposition.Decline } answer ||
                !answer.Text.StartsWith(Header(request) + "\n", StringComparison.Ordinal))
                break;

            var list = answer.Text[(Header(request).Length + 1)..];
            Defect[]? defects;
            try { defects = JsonSerializer.Deserialize<Defect[]>(list); }
            catch (JsonException) { defects = null; }
            if (defects is not { Length: > 0 } || defects.Any(defect => defect is null ||
                string.IsNullOrEmpty(defect.Code) || string.IsNullOrEmpty(defect.Path)))
                return $"Unreadable repair history for request {request.Id.Value}\n{list}";
            if (defects.Any(defect => reasons.Any(defect.Matches)))
                attempts.Add($"Prior attempt (request {request.Id.Value})\n{list}");
        }
        attempts.Reverse();
        return attempts.Count == 0 ? null : "repair-exhausted\n" + string.Join("\n", attempts) +
            $"\nCurrent attempt (request {current.Id.Value})";
    }
}
