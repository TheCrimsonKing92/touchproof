using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its in-memory kernel.
public sealed class GroupedAdmissionSelectorlessGateWaitTests
{
    [Theory]
    [InlineData(false, "acceptance-gate", "post-implementation", true)]
    [InlineData(true, "acceptance-gate", "post-implementation", true)]
    [InlineData(false, "acceptance-gate", "pre-implementation", false)]
    [InlineData(false, "operator", "post-implementation", false)]
    public void FindBlockingWait_ExemptionMatchesSelectorlessPredicate(
        bool useEmptyTestNames, string owner, string availability, bool exempt)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, AgentCatalog.Default().Agents,
            "Grouped admission for selectorless evidence");
        var wait = ProspectiveEvidenceGateResolverSelectorlessTests.CreateWait(kernel, goal,
            names: useEmptyTestNames ? [] : null, owner: owner, availability: availability);
        var pending = kernel.GetPendingHumanInput(goal.Id);
        Assert.Same(wait, Assert.Single(pending));
        Assert.Equal(useEmptyTestNames ? 0 : (int?)null, wait.TestNames?.Count);

        var blockingWait = GroupedAdmissionLandingHold.FindBlockingWait(pending, goal);

        if (exempt)
            Assert.Null(blockingWait);
        else
            Assert.Same(wait, blockingWait);
        Assert.Equal(GroupedAdmissionLandingHold.IsSelectorlessGateWait(wait), blockingWait is null);
    }
}
