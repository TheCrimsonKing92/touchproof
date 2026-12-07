using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorAcceptanceCohortIdenticalFailureTests
{
    [Fact]
    public void RetractionEvent_IsOperatorDecisionOnlyWithExactToken()
    {
        Assert.Equal(ConductEventOperatorClassifier.Decision, ConductEventOperatorClassifier.Classify(
            "cohort-attribution-retracted", "COHORT_ATTRIBUTION_RETRACTED goal=11111111 earlier=e later=l tests=3"));
        Assert.Null(ConductEventOperatorClassifier.Classify("cohort-attribution-retracted", "COHORT_ATTRIBUTION_RETRACTED_EXTRA"));
    }
}
