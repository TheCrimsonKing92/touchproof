using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    internal Func<Goal, GateReadyCandidateRevisionPair?>? CohortAttributionRevisionReader { get; set; }

    private GateReadyCandidateRevisionPair? ReadCurrentCohortAttributionRevisions(Goal goal) =>
        CohortAttributionRevisionReader is { } readPair
            ? readPair(goal)
            : SoloRepairInProcessRevisionReader.TryReadGoalPair(_executionDirectory, _integrationBranch, goal.Id);
}
