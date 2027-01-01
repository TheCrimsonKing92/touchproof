using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PriorBriefClarificationSupersession
{
    internal static void Apply(OrchestratorWorkspace workspace, Goal goal)
    {
        var brief = goal.AuthoritativeBrief;
        if (brief.Version <= 1 || brief.RecordedAt == default)
            return;

        var resolution = $"item-superseded: dismissed by brief v{brief.Version} without an operator answer";
        CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory)
            .ResolveOpenSpecClarificationsRaisedBeforeAsync(goal.Id.Value, resolution, brief.RecordedAt)
            .GetAwaiter().GetResult();
    }
}
