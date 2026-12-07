using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorAcceptanceCohortAttributedMembers
{
    internal static string Key(GoalId goalId, string candidateRevision) =>
        $"{goalId.Value}:{candidateRevision}";

    internal static string OwnChangeKey(GoalId goalId, string identity) =>
        Key(goalId, MergeTrainAcceptanceStore.OwnChangeImplicationToken(identity));
}
