using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PlannerEvidenceOwnerMismatchRouter
{
    internal static bool Observe(
        AgentOrchestratorKernel kernel, Goal goal, PlannerOperatorEvidenceConsistencyHold hold, List<string> tickLines)
    {
        var changed = false;
        foreach (var discrepancy in hold.Discrepancies.DistinctBy(item => (item.Source, item.CriterionVersion)))
        {
            var version = goal.RefinedSpecVersions.FirstOrDefault(item => item.Version == discrepancy.CriterionVersion);
            var index = discrepancy.Source.CriterionIndex - 1;
            if (version is null || index < 0 || index >= version.Spec.AcceptanceCriteria.Count)
                continue;

            var owner = AcceptanceCriterionOwnershipMarker.ResolveDeclaredEvidenceOwner(version.Spec.AcceptanceCriteria[index]);
            if (owner.Kind == DeclaredEvidenceOwnerKind.None)
                continue;

            var declaredOwner = owner.Role ?? owner.WireToken;
            var source = discrepancy.Source;
            var message = $"Planner evidence request '{source.EvidenceKey}' (source {source.StableId}) for " +
                $"criterion {source.CriterionIndex} (v{discrepancy.CriterionVersion}) names \"operator\", " +
                $"but the criterion declares \"{declaredOwner}\". Re-plan using the criterion's declared owner.";
            try
            {
                changed |= PlannerEvidenceOwnerMismatchHistory.RecordObservation(kernel, goal.Id, discrepancy, message);
            }
            catch (InvalidOperationException exception)
            {
                tickLines.Add($"[{goal.Id.Value[..8]}] Planner evidence owner mismatch retry for " +
                    $"{source.RequestingTaskId} was rejected: {exception.Message}");
            }
        }
        return changed;
    }
}
