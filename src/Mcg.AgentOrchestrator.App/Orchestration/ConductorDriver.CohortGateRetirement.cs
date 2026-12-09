namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    internal const string CohortGateRetiredReason = "cohort-gate-retired";

    private static string CohortGateMemberPairKey(ConductorAcceptanceCohortSelection selection) =>
        CohortGateRunIdentity(selection.Members.Select(member => member.GoalId.Value));
}
