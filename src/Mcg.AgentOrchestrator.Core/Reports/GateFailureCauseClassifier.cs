using System.Text.RegularExpressions;
using static Mcg.AgentOrchestrator.Core.FailureClusterReport;

namespace Mcg.AgentOrchestrator.Core;

internal static class GateFailureCauseClassifier
{
    private const string CancelledSuperseded = "cancelled-superseded";
    private const string CancelledOperator = "cancelled-operator";
    private const string Cancelled = "cancelled";
    private const string ApparatusError = "apparatus-error";
    private const string TestVerdictFailed = "test-verdict-failed";

    internal static ILookup<string, FailureClusterConductEvent> IndexCancellations(
        IEnumerable<FailureClusterConductEvent> events) =>
        events.Where(e => e.EventKind == "gate-cancel" &&
            e.Detail.StartsWith("GATE_CANCELLED ", StringComparison.Ordinal))
            .ToLookup(e => Regex.Match(e.Detail, @"(?:^|\s)attempt=([^\s;,""']+)").Groups[1].Value,
                StringComparer.Ordinal);

    internal static string Classify(string outcome, string? attempt, string goal,
        ILookup<string, FailureClusterConductEvent> cancellations)
    {
        var operatorCancelled = false;
        if (attempt is not null)
        {
            foreach (var cancel in cancellations[attempt])
            {
                if (!MatchesGoal(goal, cancel)) continue;
                switch (Token(cancel.Detail, "reason"))
                {
                    case "candidate-superseded" or "cohort-member-reopened":
                        return CancelledSuperseded;
                    case "operator":
                        operatorCancelled = true;
                        break;
                }
            }
        }

        if (operatorCancelled) return CancelledOperator;
        return outcome.ToLowerInvariant() switch
        {
            "cancelled" => Cancelled,
            "faulted" or "infrastructurefailure" => ApparatusError,
            "failed" => TestVerdictFailed,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Expected a cost-bearing gate outcome.")
        };
    }

    private static bool MatchesGoal(string goal, FailureClusterConductEvent cancel) =>
        goal == "unknown" || SameGoal(goal, cancel.GoalId) || SameGoal(goal, Token(cancel.Detail, "goal")) ||
        MemberList(cancel.Detail)?.Split('+', ',').Any(member => SameGoal(goal, member)) == true;
}
