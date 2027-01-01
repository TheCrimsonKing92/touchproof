using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class AttentionEvidenceTranscriptionHoldView
{
    internal sealed record Row(string GoalId, string HeldRequestId, string DeclaredRole, int? CriterionNumber,
        string? TranscriptionRoundId, string? TranscriptionRoundStatus, int? TranscriptionRoundNumber,
        string NextAction);

    internal static IReadOnlyList<Row> Rows(IEnumerable<AgentOrchestratorKernel> kernels)
    {
        var rows = new List<Row>();
        var seen = new HashSet<GoalId>();
        foreach (var kernel in kernels)
        {
            var requests = kernel.HumanInputRequests.ToLookup(request => request.GoalId);
            foreach (var goal in kernel.Goals)
            {
                if (!seen.Add(goal.Id))
                    continue;
                var held = OperatorAnswerTranscriptionHold.SelectHeld(requests[goal.Id], goal);
                if (held is null)
                    continue;

                var target = OperatorAnswerTranscriptionRoute.LatestTarget(goal, held);
                var role = target?.RequiredRole.ToString() ?? CanonicalRole(held.EvidenceOwner!);
                var number = held.PlannerIdentity?.CriterionIndex ?? held.PlannerEvidence?.CriterionIndex;
                rows.Add(new Row(goal.Id.Value, held.Id.Value, role, number is > 0 ? number : null,
                    target?.Id.Value, target?.Status.ToString(), target is null ? null : TaskDisplayNumber.Resolve(goal, target.Id),
                    $"The {role} commits the evidence, or the operator closes the criterion."));
            }
        }
        return rows;
    }

    internal sealed record ReleaseRow(string GoalId, string RequestId, int? CriterionNumber, string ReleaseReason);

    internal static IReadOnlyList<ReleaseRow> ReleaseRows(IEnumerable<AgentOrchestratorKernel> kernels)
    {
        var rows = new List<ReleaseRow>();
        var seen = new HashSet<GoalId>();
        foreach (var kernel in kernels)
        {
            var requests = kernel.HumanInputRequests.ToLookup(request => request.GoalId);
            foreach (var goal in kernel.Goals.Where(goal => seen.Add(goal.Id)))
            {
                foreach (var (request, reason) in OperatorAnswerTranscriptionHold.SelectReleased(requests[goal.Id], goal))
                {
                    var number = request.PlannerIdentity?.CriterionIndex ?? request.PlannerEvidence?.CriterionIndex;
                    rows.Add(new(goal.Id.Value, request.Id.Value, number is > 0 ? number : null, reason));
                }
            }
        }
        return rows;
    }

    private static string CanonicalRole(string owner)
    {
        var name = owner.Trim();
        return string.Equals(name, "worker", StringComparison.OrdinalIgnoreCase)
            ? nameof(AgentRole.Developer) : Enum.Parse<AgentRole>(name, ignoreCase: true).ToString();
    }
}
