using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class OperatorLessonGoalSupport
{
    internal static AgentOrchestratorKernel Complete(AgentOrchestratorKernel kernel, GoalId id)
    {
        var snapshot = kernel.ExportSnapshot();
        return AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal.Id == id.Value
                ? goal with { Status = GoalStatus.Completed } : goal).ToArray()
        });
    }

    internal static OperatorIntentCoordinator WithProductionLandedCheck(OperatorLessonHarness fixture) =>
        new(fixture.IntentStore, utcNow: () => fixture.Now)
        {
            Lessons = new OperatorLessonIntentServices(fixture.LessonStore,
                new AdjudicationEvidenceResolver(fixture.Root), _ => null,
                IsGoalLanded: OperatorIntentCoordinator.BuildLessonLandedPredicate(fixture.Root))
        };
}
