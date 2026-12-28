using System.Text.Json;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.Core;

public enum UnchangedCandidateAction
{
    Proceed,
    Hold,
    Route,
    Escalate
}

public sealed record UnchangedCandidateFacts(string GoalId)
{
    private const string RoutedFindingIdsFact = "routedFindingIds";

    public string Role { get; init; } = string.Empty;
    public string PriorVerdictTaskId { get; init; } = string.Empty;
    public string PriorVerdictAt { get; init; } = string.Empty;
    public string PriorVerdict { get; init; } = string.Empty;
    public string CandidateIdentity { get; init; } = string.Empty;
    public string RoutedFindingIds { get; private init; } = string.Empty;

    public string RecoveryRetry { get; init; } = string.Empty;

    internal bool HasReviewerFindingRoute =>
        Role == nameof(AgentRole.Reviewer) && PriorVerdict == "needs-work" && RoutedFindingIds.Length > 0;

    public static UnchangedCandidateFacts From(GoalId goalId, UnchangedCandidateHoldReason reason) =>
        new(goalId.Value)
        {
            Role = reason.Role.ToString(),
            PriorVerdictTaskId = reason.PriorVerdictTaskId.Value,
            PriorVerdictAt = reason.PriorVerdictAt.ToString("O"),
            PriorVerdict = reason.PriorVerdict,
            CandidateIdentity = reason.CandidateIdentity.Canonical
        };

    public UnchangedCandidateFacts WithRoutedFindingIds(IEnumerable<string> ids)
    {
        var ordered = ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (ordered.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Routed finding ids must be non-empty.", nameof(ids));

        return this with { RoutedFindingIds = ordered.Length == 0 ? string.Empty : JsonSerializer.Serialize(ordered) };
    }

    public IReadOnlyList<PolicyDecisionFact> ToRecordedFacts()
    {
        var facts = new List<PolicyDecisionFact>
        {
            new("goalId", GoalId),
            new("role", Role),
            new("priorVerdictTaskId", PriorVerdictTaskId),
            new("priorVerdictAt", PriorVerdictAt),
            new("priorVerdict", PriorVerdict),
            new("candidateIdentity", CandidateIdentity)
        };
        if (RecoveryRetry.Length > 0)
            facts.Add(new("recoveryRetry", RecoveryRetry));
        if (HasReviewerFindingRoute)
            facts.Add(new(RoutedFindingIdsFact, RoutedFindingIds));
        return facts.AsReadOnly();
    }

    public static UnchangedCandidateFacts FromRecordedFacts(IReadOnlyList<PolicyDecisionFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Count is not (6 or 7))
            throw new InvalidOperationException("Unchanged candidate replay requires six named facts or seven with routed finding ids.");

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fact in facts)
        {
            if (fact is null || fact.Name is null || fact.Value is null || !values.TryAdd(fact.Name, fact.Value))
                throw new InvalidOperationException("Invalid or duplicate unchanged candidate fact.");
        }

        string Read(string name) => values.TryGetValue(name, out var value)
            ? value
            : throw new InvalidOperationException($"Missing unchanged candidate fact '{name}'.");

        var restored = new UnchangedCandidateFacts(Read("goalId"))
        {
            Role = Read("role"),
            PriorVerdictTaskId = Read("priorVerdictTaskId"),
            PriorVerdictAt = Read("priorVerdictAt"),
            PriorVerdict = Read("priorVerdict"),
            CandidateIdentity = Read("candidateIdentity")
        };
        if (facts.Count == 6)
            return restored;

        if (values.TryGetValue("recoveryRetry", out var recovery))
        {
            if (restored.Role != nameof(AgentRole.Developer) || restored.PriorVerdict != "revision-requested" ||
                string.IsNullOrWhiteSpace(recovery))
                throw new InvalidOperationException("Invalid Developer recovery retry.");
            return restored with { RecoveryRetry = recovery };
        }
        var recordedIds = Read(RoutedFindingIdsFact);
        string[]? ids;
        try
        {
            ids = JsonSerializer.Deserialize<string[]>(recordedIds);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Invalid routed finding ids in unchanged candidate replay.", exception);
        }
        if (ids is not { Length: > 0 } || ids.Any(string.IsNullOrWhiteSpace) ||
            ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new InvalidOperationException("Invalid routed finding ids in unchanged candidate replay.");

        restored = restored with { RoutedFindingIds = recordedIds };
        if (!restored.HasReviewerFindingRoute)
            throw new InvalidOperationException("Routed finding ids require a Reviewer needs-work verdict.");

        return restored;
    }
}

public sealed record UnchangedCandidateDecision(
    UnchangedCandidateAction Action,
    int DiscriminatingRung,
    string DiscriminatingEvidence,
    string Reason,
    UnchangedCandidateFacts Facts)
{
    public PolicyDecisionRecord ToRecord() => new(
        UnchangedCandidatePolicy.StageName, Action.ToString(), DiscriminatingRung,
        DiscriminatingEvidence, Reason, Facts.ToRecordedFacts());
}

public static class UnchangedCandidatePolicy
{
    public const string StageName = "unchanged-candidate";

    public static UnchangedCandidateDecision Evaluate(UnchangedCandidateFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        // Rung 0: no prior verdict holds this candidate.
        if (facts.PriorVerdict.Length == 0)
            return new(UnchangedCandidateAction.Proceed, 0, "proceed",
                "Unchanged candidate check may proceed.", facts);

        if (facts.HasReviewerFindingRoute)
            return new(UnchangedCandidateAction.Route, 2, "developer-retry-new-source-finding",
                $"UNCHANGED_CANDIDATE_FINDING_ROUTE role={facts.Role} verdict={facts.PriorVerdict} " +
                $"verdictTask={facts.PriorVerdictTaskId} verdictAt={facts.PriorVerdictAt} " +
                $"identity={facts.CandidateIdentity} exit=developer-retry cause={RetryCause.NewSourceFinding} " +
                $"routedFindingIds={facts.RoutedFindingIds}", facts);

        if (facts.Role == nameof(AgentRole.Developer) && facts.PriorVerdict == "revision-requested" &&
            facts.RecoveryRetry.Length > 0)
        {
            var admitted = facts.RecoveryRetry == nameof(RetryCause.ContractClarification);
            return new(admitted ? UnchangedCandidateAction.Route : UnchangedCandidateAction.Escalate, 3,
                admitted ? "developer-automatic-retry" : "developer-automatic-retry-failed",
                $"UNCHANGED_CANDIDATE_RECOVERY verdict={facts.PriorVerdict} verdictTask={facts.PriorVerdictTaskId} " +
                $"verdictAt={facts.PriorVerdictAt} identity={facts.CandidateIdentity} " +
                (admitted ? $"exit=developer-retry cause={facts.RecoveryRetry}" : $"exit=escalate step={facts.RecoveryRetry}"), facts);
        }

        // Rung 1: attribute the unchanged-candidate hold using only the supplied facts.
        return new(UnchangedCandidateAction.Hold, 1, "unchanged-candidate",
            $"UNCHANGED_CANDIDATE role={facts.Role} verdict={facts.PriorVerdict} " +
            $"verdictTask={facts.PriorVerdictTaskId} verdictAt={facts.PriorVerdictAt} " +
            $"identity={facts.CandidateIdentity}. Change the candidate, submit operator retry guidance " +
            "for this role, or use human adjudication to re-open it.", facts);
    }
}
