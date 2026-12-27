using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

internal static class LandingCompletionDecisionAssertions
{
    internal static PolicyDecisionRecord AssertDecisionAndPayload(ConductorAdvanceOutcome outcome, string stage, string action,
        int rung, string evidence, string reason, string state, string? kind)
    {
        var decision = Assert.IsType<PolicyDecisionRecord>(outcome switch
        {
            ConductorAdvanceOutcome.Held held => held.Decision,
            ConductorAdvanceOutcome.Escalated escalated => escalated.Decision,
            ConductorAdvanceOutcome.Done done => done.Decision,
            _ => throw new InvalidOperationException("Expected a held, escalated or done outcome.")
        });
        Assert.Equal(stage, decision.Stage);
        Assert.Equal(action, decision.Action);
        Assert.Equal(rung, decision.Rung);
        Assert.Equal(evidence, decision.DiscriminatingEvidence);
        Assert.Equal(reason, decision.Reason);
        var payload = VerifiedAcceptanceEscalationDecision.BuildTickOutcomePayload(outcome);
        Assert.Equal(outcome is ConductorAdvanceOutcome.Held ? "Held" : outcome is ConductorAdvanceOutcome.Done ? "Done" : "Escalated", payload.OutcomeKind);
        Assert.Equal(state, payload.LifecycleState);
        Assert.Equal(kind, payload.EscalationKind);
        var copied = Assert.IsType<PolicyDecisionRecord>(payload.Decision);
        Assert.Equal(decision.Stage, copied.Stage);
        Assert.Equal(decision.Action, copied.Action);
        Assert.Equal(decision.Rung, copied.Rung);
        Assert.Equal(decision.DiscriminatingEvidence, copied.DiscriminatingEvidence);
        Assert.Equal(decision.Reason, copied.Reason);
        Assert.Equal(stage == "landing-completion" ? 18 : 6, decision.Facts.Count);
        Assert.Equal(decision.Facts.Count, copied.Facts.Count);
        for (var index = 0; index < decision.Facts.Count; index++)
        {
            Assert.Equal(decision.Facts[index].Name, copied.Facts[index].Name);
            Assert.Equal(decision.Facts[index].Value, copied.Facts[index].Value);
        }
        return decision;
    }

    internal static void AssertFact(PolicyDecisionRecord decision, string name, string value) =>
        Assert.Equal(value, Assert.Single(decision.Facts, fact => fact.Name == name).Value);
}
