using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record AcceptanceHeldEvidenceRow(
    string Action, string Reason, int DecisionCount, long Bytes, int Unmeasured);

// Counts decision records independently, including overlapping or repeated held paths.
internal sealed record AcceptanceHeldEvidenceSummary(IReadOnlyList<AcceptanceHeldEvidenceRow> Rows)
{
    internal static AcceptanceHeldEvidenceSummary FromDecisions(IEnumerable<EvidenceRetentionDecision> decisions)
    {
        var rows = decisions.Where(decision => decision.Action != EvidenceRetentionAction.Deleted &&
                (decision.Family == EvidenceArtifactFamily.AcceptanceGateAttempts ||
                 decision.Family == EvidenceArtifactFamily.PreReviewEvidenceAttempts &&
                 EvidenceRetentionPolicy.IsOwnerRecordFaultReason(decision.Reason)))
            .GroupBy(decision => (Action: decision.Action.ToString(), decision.Reason))
            .Select(group =>
            {
                long bytes = 0;
                var unmeasured = 0;
                var count = 0;
                foreach (var decision in group)
                {
                    count++;
                    if (TryMeasure(decision.Path, out var measured)) bytes += measured;
                    else unmeasured++;
                }
                return new AcceptanceHeldEvidenceRow(group.Key.Action, group.Key.Reason, count, bytes, unmeasured);
            }).OrderBy(row => row.Action, StringComparer.Ordinal)
            .ThenBy(row => row.Reason, StringComparer.Ordinal).ToArray();
        return new(rows);
    }

    private static bool TryMeasure(string path, out long bytes)
    {
        bytes = 0;
        try
        {
            var walk = DirectorySizeWalker.Default.Measure(path, stopOnFailure: true);
            if (!walk.Complete) return false;
            bytes = walk.Bytes;
            return true;
        }
        // A failed or partial measurement contributes no bytes and cannot break snapshot publication.
        catch (Exception) { return false; }
    }
}
