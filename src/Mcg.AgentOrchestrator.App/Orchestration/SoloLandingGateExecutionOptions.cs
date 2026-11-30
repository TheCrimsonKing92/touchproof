using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloLandingGateExecutionOptions
{
    internal static AcceptanceRunExecutionOptions Create(Goal goal, IEnumerable<HumanInputRequest>? answeredRequests = null,
        ConductorAutonomyPolicy? policy = null) =>
        new(
            AttemptMemberGoalIds: [goal.Id],
            GateTestObligationSelectors: GateTestObligationEffectiveSelectors.ForMembers([goal], [goal.Id], answeredRequests),
            MemberTestRemovals: MemberDeclaredTestRemovals.FromMembers([(goal.Id, goal.Objective)]),
            PreReviewEvidenceReceipts: SnapshotPreReviewEvidence(goal))
        {
            TreeOutputStoreMaxBytes = policy is null ? null : TreeBuildOutputStoreBudget.Resolve(policy.TreeOutputStoreMaxBytes)
        };

    internal static AcceptanceRunExecutionOptions ForParallel(AcceptanceRunExecutionOptions options, Goal goal,
        IEnumerable<HumanInputRequest>? answeredRequests, ConductorAutonomyPolicy policy) => options with
        {
            GateTestObligationSelectors = GateTestObligationEffectiveSelectors.ForMembers([goal], [goal.Id], answeredRequests),
            TreeOutputStoreMaxBytes = TreeBuildOutputStoreBudget.Resolve(policy.TreeOutputStoreMaxBytes)
        };

    internal static IReadOnlyList<PreReviewEvidenceReceipt> SnapshotPreReviewEvidence(Goal goal) =>
        goal.Tasks.SelectMany(task => task.PreReviewEvidenceHistory).ToArray();
}
