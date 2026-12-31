using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

internal static class LandingCompletionDecisionAssertions
{
    internal static PolicyDecisionRecord AssertDecisionAndPayload(ConductorAdvanceOutcome outcome, string stage, string action,
        int rung, string evidence, string reason, string state, string? kind)
        => LandingDecisionAssertions.AssertDecisionAndPayload(outcome, stage, action, rung, evidence, reason, state, kind);

    internal static void AssertFact(PolicyDecisionRecord decision, string name, string value) =>
        LandingDecisionAssertions.AssertFact(decision, name, value);
}
