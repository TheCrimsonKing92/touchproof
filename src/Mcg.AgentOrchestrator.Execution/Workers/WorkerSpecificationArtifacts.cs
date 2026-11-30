using Mcg.AgentOrchestrator.Core;
using System.Text;
using WorkerContextSemanticSource = Mcg.AgentOrchestrator.Infrastructure.WorkerProfileDispatcher.WorkerContextSemanticSource;

namespace Mcg.AgentOrchestrator.Infrastructure;

/// <summary>Contributes current delivery views and their preserved authoritative sources.</summary>
internal static class WorkerSpecificationArtifacts
{
    internal static bool AddObjective(
        Goal goal,
        Action<WorkerContextSemanticSource, string, ContextArtifactKind, byte[], ContextDeliveryMode?> addSource)
    {
        var projectedObjective = CurrentSpecificationProjection.ProjectObjective(goal.Objective, goal.RefinedSpec);
        var objectiveChanged = !projectedObjective.Equals(goal.Objective, StringComparison.Ordinal);
        addSource(WorkerContextSemanticSource.GoalObjective, "goal/objective.md", ContextArtifactKind.TaskObjective,
            Encoding.UTF8.GetBytes(goal.Objective), objectiveChanged ? ContextDeliveryMode.OnDemandFile : null);
        if (objectiveChanged)
            addSource(WorkerContextSemanticSource.GoalObjective, "goal/current-objective.md", ContextArtifactKind.TaskObjective,
                Encoding.UTF8.GetBytes(projectedObjective), null);
        return objectiveChanged;
    }

    internal static void AddSpecification(
        Goal goal,
        bool objectiveChanged,
        IReadOnlyList<HumanInputRequest> humanInputRequests,
        Action<WorkerContextSemanticSource, string, ContextArtifactKind, byte[], ContextDeliveryMode?> addSource)
    {
        var projectionChanged = false;
        byte[]? historyBytes = null;
        if (goal.RefinedSpec is { } refinedSpec)
        {
            var sourceBytes = CurrentSpecificationProjection.SourceBytes(refinedSpec);
            var projectedBytes = CurrentSpecificationProjection.Project(refinedSpec);
            projectionChanged = !sourceBytes.AsSpan().SequenceEqual(projectedBytes);
            addSource(
                WorkerContextSemanticSource.RefinedSpec,
                CriterionWaiverProjection.RefinedSpecArtifactIdentity,
                ContextArtifactKind.AcceptanceCriteria,
                sourceBytes,
                projectionChanged ? ContextDeliveryMode.OnDemandFile : null);
            if (projectionChanged)
                addSource(WorkerContextSemanticSource.RefinedSpec, "goal/current-specification.json", ContextArtifactKind.AcceptanceCriteria,
                    projectedBytes, null);
            // Redact the waiver text before serialization so artifact references retain their exact spelling.
            if (CriterionWaiverProjection.ProjectForDelivery(goal, content =>
                HumanInputRetractionPolicy.Apply(content, humanInputRequests, refinedSpec.ClarificationAnswerHistory)) is { } waiverDelivery)
            {
                addSource(WorkerContextSemanticSource.RefinedSpec, CriterionWaiverProjection.ArtifactIdentity,
                    ContextArtifactKind.AcceptanceCriteria, waiverDelivery.Projection, null);
                historyBytes = waiverDelivery.RequiredHistory;
            }
        }
        // Actual stored versions and supersession relationships, never reconstructed history.
        if (historyBytes is not null || objectiveChanged || goal.BriefVersions.Count > 1 || goal.RefinedSpecVersions.Count > 1 || projectionChanged)
            addSource(WorkerContextSemanticSource.RefinedSpec, CriterionWaiverProjection.SpecificationHistoryArtifactIdentity,
                ContextArtifactKind.RegisteredContext, historyBytes ?? CriterionWaiverProjection.SerializeSpecificationHistory(goal),
                ContextDeliveryMode.OnDemandFile);
    }
}
