using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using static SpecRefinerAskRuleTests;

// Parallel-safe: scenarios use a private temporary directory and a fake base revision.
public sealed class BriefGapCheckTests
{
    [Fact]
    public Task OwnershipGapRaisesOneTemplateClarification() => AssertSingleGap(
        Scenario.CompleteBrief.Replace("## Scope", """
            2. The error is returned. Developer owns; TEST-VERIFIABLE.

            ## Scope
            """, StringComparison.Ordinal),
        "CriterionOwnership",
        "Acceptance criterion 2 is missing an executing role. Who owns it and which role executes its verification?");

    [Fact]
    public Task MissingPathGapRaisesOneTemplateClarification() => AssertSingleGap(
        WithMissingPath,
        "MissingPath",
        $"Repository path 'src/Missing.cs' does not exist at base revision '{Scenario.Revision}'. What existing path should be used, or should this path be marked new?");

    [Fact]
    public Task UnresolvedCitationGapRaisesOneTemplateClarification() => AssertSingleGap(
        Scenario.CompleteBrief.Replace("`src/Service.cs:2`", "`src/Service.cs:9999` and `:09999`", StringComparison.Ordinal),
        "UnresolvedCitation",
        $"Source citation 'src/Service.cs:9999' does not resolve at base revision '{Scenario.Revision}'. What citation should replace it?");

    [Fact]
    public Task OutOfScopePathGapRaisesOneTemplateClarification() => AssertSingleGap(
        Scenario.CompleteBrief
            .Replace("Update `src/Service.cs`.", "Update `src/Other.cs`.", StringComparison.Ordinal)
            .Replace(Scenario.CompletedCriterion, "The result from `src/Other.cs` is returned.", StringComparison.Ordinal),
        "OutOfScopePath",
        "Repository path 'src/Other.cs' is outside every Scope entry. Which Scope entry should cover it, or what in-scope path should replace it?");

    [Fact]
    public async Task BuildDirectoryContainingScopedFilesRaisesNoGap()
    {
        using var scenario = new Scenario(Scenario.CompleteBrief
            .Replace("Update `src/Service.cs`.", "Update the scoped files in `src/`.", StringComparison.Ordinal)
            .Replace("- `src/Service.cs`", "- `src/Service.cs`\n- `src/Other.cs`", StringComparison.Ordinal));

        var result = await scenario.Refine();

        Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        Assert.Empty(result.Spec.OpenQuestions);
        Assert.Empty(scenario.Collaboration.Items);
    }

    [Fact]
    public async Task CriterionFileRaisesScopeGapOnlyWhenAlsoNamedInBuild()
    {
        var brief = Scenario.CompleteBrief.Replace(Scenario.CompletedCriterion,
            "The result from `src/Other.cs` is returned.", StringComparison.Ordinal);
        using var scenario = new Scenario(brief);

        var result = await scenario.Refine();

        Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        Assert.Empty(result.Spec.OpenQuestions);
        Assert.Empty(scenario.Collaboration.Items);

        await AssertSingleGap(brief.Replace("Update `src/Service.cs`.", "Update `src/Other.cs`.", StringComparison.Ordinal),
            "OutOfScopePath",
            "Repository path 'src/Other.cs' is outside every Scope entry. Which Scope entry should cover it, or what in-scope path should replace it?");
    }

    [Fact]
    public async Task MarkedNewFilesInExplicitScopeDoNotRaiseGaps()
    {
        using var scenario = new Scenario(Scenario.CompleteBrief
            .Replace("Update `src/Service.cs`.", "Create `src/New.cs`.", StringComparison.Ordinal)
            .Replace("- `src/Service.cs`", "- `src/*.cs`", StringComparison.Ordinal));

        var result = await scenario.Refine();

        Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        Assert.Empty(result.Spec.OpenQuestions);
        Assert.Empty(scenario.Collaboration.Items);
    }

    [Fact]
    public async Task BareTokensInBuildAndCriteriaDoNotRaiseClarifications()
    {
        using var scenario = new Scenario(Scenario.CompleteBrief
            .Replace("Update `src/Service.cs`.",
                "Update `src/Service.cs` to report `conductor.tick` and `net8.0`.", StringComparison.Ordinal)
            .Replace(Scenario.CompletedCriterion,
                "The result includes `0.95`, `state.db`, `receipt.json`, `curl.exe`, and `.orchestrator`.",
                StringComparison.Ordinal));

        var result = await scenario.Refine();

        Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        Assert.Empty(result.Spec.OpenQuestions);
        Assert.Empty(scenario.Collaboration.Items);
        Assert.Equal(GoalRefinementReadiness.Ready, GoalRefinementGate.Evaluate(
            scenario.Goal, null, new GoalRefinementClarificationFacts(scenario.Collaboration.Items)).Readiness);
    }

    internal static string WithMissingPath => Scenario.CompleteBrief.Replace("`src/Service.cs`", "`src/Missing.cs`", StringComparison.Ordinal);

    private static async Task AssertSingleGap(string brief, string kind, string question)
    {
        using var scenario = new Scenario(brief);

        var result = await scenario.Refine();

        Assert.Equal(RefinementOutcome.AwaitingClarification, result.Outcome);
        var recorded = Assert.Single(result.Spec.OpenQuestions);
        Assert.Equal("Open", recorded.Status);
        Assert.Equal(kind, recorded.ForkKind);
        Assert.Equal(question, recorded.Question);
        var item = Assert.Single(scenario.Collaboration.Items);
        Assert.Equal(CollaborationItemType.Clarification, item.Type);
        Assert.Equal(recorded.Id, item.CorrelationKey);
        Assert.Equal($"Question: {question}", item.Body.Split('\n')[0]);
    }
}
