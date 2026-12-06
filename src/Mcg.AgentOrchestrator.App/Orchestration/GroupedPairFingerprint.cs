namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class GroupedPairFingerprint
{
    internal static string Compute(GateReadyCandidateProjection first, GateReadyCandidateProjection second) =>
        $"{first.GoalId.Value}:{first.OwnChangeIdentity ?? first.CandidateRevision}:{second.GoalId.Value}:{second.OwnChangeIdentity ?? second.CandidateRevision}:{first.MainRevision}";
}
