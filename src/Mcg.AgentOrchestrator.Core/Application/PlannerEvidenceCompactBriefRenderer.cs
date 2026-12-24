namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerEvidenceCompactBriefRenderer
{
    internal static List<string> Build(Goal goal, IEnumerable<HumanInputRequest> requests)
    {
        var version = goal.AuthoritativeBrief.Version;
        return requests.Where(item => item.GoalId == goal.Id && item.PlannerEvidence is not null)
            .Select(item => RenderRequest(item, item.PlannerEvidence!, version))
            .Concat(goal.GateTestObligations.Select(item => RenderObligation(item, version)))
            .ToList();
    }

    private static string RenderRequest(HumanInputRequest request, PlannerEvidencePayload payload, int version)
    {
        var id = Escape(request.PlannerIdentity?.StableId ?? request.Id.Value);
        if (request.PlannerIdentity?.BriefVersion != version)
        {
            var scope = request.PlannerIdentity is null ? "historical/unversioned" : "historical";
            return $"- historical criterion={payload.CriterionIndex}; id={id}; scope={scope}";
        }

        var state = request.IsCompleted ? "answered" : "pending";
        var line = $"- request criterion={payload.CriterionIndex}; key={Escape(payload.EvidenceKey)}; " +
            $"owner={Escape(request.EvidenceOwner ?? "operator")}; state={state}; availability={Escape(payload.Availability)}; id={id}";
        return request.IsCompleted ? line : line + BlockerDetails(payload, request.ResumeCommand);
    }

    private static string RenderObligation(GateTestObligation obligation, int version)
    {
        var payload = obligation.PlannerEvidence;
        var id = Escape(obligation.PlannerIdentity?.StableId ?? obligation.Id);
        var criterion = (obligation.PlannerIdentity?.CriterionIndex ?? payload?.CriterionIndex)?.ToString() ?? "untyped";
        if (obligation.BriefVersion != version)
            return $"- historical criterion={criterion}; id={id}; scope=historical";

        var selectors = string.Join(",", obligation.Selectors.Select(value => Escape(value).Replace(",", "\\,")));
        const string state = "owner=acceptance-gate; state=awaiting-acceptance";
        if (payload is null)
            return $"- obligation criterion={criterion}; {state}; availability=post-implementation; id={id}; selectors={selectors}";

        var line = $"- obligation criterion={criterion}; key={Escape(payload.EvidenceKey)}; {state}; " +
            $"availability={Escape(payload.Availability)}; id={id}; selectors={selectors}";
        return payload.Availability == "post-implementation" && obligation.Selectors.Count > 0
            ? line
            : line + BlockerDetails(payload, "Acceptance executes exact-candidate selectors");
    }

    private static string BlockerDetails(PlannerEvidencePayload payload, string next) =>
        $"; needed={Escape(payload.Needed)}; reason={Escape(payload.Reason)}; next={Escape(next)}";

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace(";", "\\;")
        .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\v", "\\v").Replace("\f", "\\f")
        .Replace("\u0085", "\\u0085").Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");
}
