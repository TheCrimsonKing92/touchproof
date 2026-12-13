using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AcceptanceCohortWorkflowTestsGateOutcomes : AcceptanceCohortWorkflowTests
{
    [Fact]
    public void RatchetBreachWithoutTrx_IsContentFailure()
    {
        var result = new AcceptanceVerificationResult(
            Passed: false,
            Skipped: false,
            ExitCode: 1,
            OutputTail: "source size breach",
            Checks: [new AcceptanceCheckResult("source size ratchet preflight", false, 1, "breach")]);

        Assert.Equal(
            AcceptanceCohortGateOutcome.Failed,
            ConductorDriver.ClassifyCohortVerification(result));
    }
}
