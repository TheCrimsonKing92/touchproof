using Mcg.AgentOrchestrator.Core;

// The scenario owns its Git repository and receipt store.
public sealed class PassedCohortReceiptSeededScenarioTests
{
    [Fact]
    public void Scenario_SeedsOneAuthoritativePassedReceiptWithoutRunningGate()
    {
        using var scenario = new PassedCohortReceiptApprovalHoldTests.Scenario();

        Assert.Equal(0, scenario.Verifier.RunCount);
        Assert.Empty(scenario.Driver.GetActiveCohortGateMemberGoalIds());
        var receipt = Assert.Single(scenario.Store.ReadPassedReceiptsForGoal(scenario.Goals[0].Id));
        Assert.Equal(scenario.Receipt.ReceiptId, receipt.ReceiptId);
        Assert.Equal(AcceptanceCohortGateOutcome.Passed, receipt.Outcome);
        Assert.True(receipt.HasAuthoritativeLandingEvidence);
    }
}
