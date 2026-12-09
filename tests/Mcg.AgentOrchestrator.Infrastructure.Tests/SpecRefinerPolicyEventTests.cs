using Mcg.AgentOrchestrator.Core;
using static SpecRefinerAskRuleTests;

// Parallel-safe: all mutable state, including the refiner's output directory, is scenario-local.
public sealed class SpecRefinerPolicyEventTests
{
    [Fact]
    public async Task PolicyDecisionEventCarriesThreeCounts()
    {
        using var scenario = new Scenario(
            BriefGapCheckTests.WithMissingPath.Replace(Scenario.CompletedCriterion, Scenario.InfeasibleCriterion, StringComparison.Ordinal),
            [
                new Fork("security", "Which boundary is trusted?", "Use the existing boundary."),
                new Fork("architecture", "Where should this code reside?", "Inside the service."),
                new Fork("external-contract", "Which response shape applies?", "The current shape.")
            ]);

        await scenario.Refine();
        await scenario.Refine();

        Assert.Equal(3, scenario.Collaboration.Items.Count);
        Assert.Equal(
            "Spec refiner ask policy: gaps_asked=1; feasibility_security_asked=2; forks_decided=2; brief_version=1",
            Receipt(scenario));
    }

    [Fact]
    public async Task PolicyDecisionEventIncludesZeroCounts()
    {
        using var scenario = new Scenario(Scenario.CompleteBrief);

        await scenario.Refine();

        Assert.Equal(
            "Spec refiner ask policy: gaps_asked=0; feasibility_security_asked=0; forks_decided=0; brief_version=1",
            Receipt(scenario));
    }

    private static string Receipt(Scenario scenario) =>
        Assert.Single(scenario.Goal.Timeline, entry => entry.Kind == ProgressKind.GoalPolicyDecision &&
            entry.Message.StartsWith("Spec refiner ask policy:", StringComparison.Ordinal)).Message;
}
