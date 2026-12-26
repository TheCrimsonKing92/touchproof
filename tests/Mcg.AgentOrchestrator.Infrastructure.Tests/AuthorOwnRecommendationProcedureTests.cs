using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Xunit;

// Parallel-safe: each render uses only local immutable input.
public sealed class AuthorOwnRecommendationProcedureTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("feasibility")]
    [InlineData("planner-brief-amendment")]
    [InlineData("planner-criterion-rewrite")]
    [InlineData("worker-file-request")]
    [InlineData("planner-prerequisite-evidence")]
    [InlineData("prospective-acceptance-evidence")]
    public void ProcedureRendersForEveryQuestionKind(string? forkKind)
    {
        var prompt = Render(forkKind);

        Assert.Contains(ConductorAuthorPrompt.OwnRecommendationProcedure, prompt, StringComparison.Ordinal);
        Assert.Contains("Before returning ask-owner for any question", prompt, StringComparison.Ordinal);
        Assert.Contains("Step 1. Write the recommendation you would give the owner", prompt, StringComparison.Ordinal);
        Assert.Contains("Step 2. Check it against every owner boundary and the brief's stated limits", prompt, StringComparison.Ordinal);
        Assert.Contains("no new reads or scans", prompt, StringComparison.Ordinal);
        Assert.Contains("change what a criterion proves", prompt, StringComparison.Ordinal);
        Assert.Contains("alter a number, threshold or bar", prompt, StringComparison.Ordinal);
        Assert.Contains("approve a protected path", prompt, StringComparison.Ordinal);
        Assert.Contains("widen agent authority", prompt, StringComparison.Ordinal);
        Assert.Contains("set direction", prompt, StringComparison.Ordinal);
        Assert.Contains("spend beyond budget", prompt, StringComparison.Ordinal);
        Assert.Contains("waive acceptance", prompt, StringComparison.Ordinal);
        Assert.Contains("take an irreversible action", prompt, StringComparison.Ordinal);
        Assert.Contains("disclose externally", prompt, StringComparison.Ordinal);
        Assert.Contains("Step 3. If it crosses no boundary or limit and readable evidence supports it, return kind answer applying the recommendation", prompt, StringComparison.Ordinal);
        Assert.Contains("Name the limit it respects in text and cite the supporting source lines or recorded runtime files in evidenceReferences", prompt, StringComparison.Ordinal);
        Assert.Contains("If a requested source is missing, name it and apply only a fallback that meets the same checks", prompt, StringComparison.Ordinal);
        Assert.Contains("Step 4. Otherwise return ask-owner", prompt, StringComparison.Ordinal);
        Assert.Contains("quote the recommendation line that crosses the boundary or limit and name that boundary or limit", prompt, StringComparison.Ordinal);
        Assert.Contains("quote the unsupported recommendation line and identify the missing support", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void PlainQuestionOmitsDeferWord()
    {
        Assert.DoesNotContain("defer", Render(null), StringComparison.OrdinalIgnoreCase);
    }

    private static string Render(string? forkKind)
    {
        var item = new ConductorAuthorItem(OperatorAnswerTargetKind.HumanInput, "item", "goal", "question", forkKind);
        return ConductorAuthorPrompt.Render(new ConductorAuthorRoundInput(item, "brief", "spec", null));
    }
}
