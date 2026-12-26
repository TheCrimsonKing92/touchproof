using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Xunit;

// Parallel-safe: each render uses only local immutable input.
public sealed class AuthorProspectiveEvidenceProcedureTests
{
    [Fact]
    public void ProspectiveRequestIncludesEvidenceRules()
    {
        var prompt = Render("prospective-acceptance-evidence");

        Assert.Contains(ConductorAuthorPrompt.ProspectiveAcceptanceEvidence, prompt, StringComparison.Ordinal);
        Assert.Contains("Return ask-owner if answering would change what a criterion proves, alter a number, threshold or bar", prompt, StringComparison.Ordinal);
        Assert.Contains("approve a protected path, widen agent authority or set direction", prompt, StringComparison.Ordinal);
        Assert.Contains("""{"kind":"defer"}""", prompt, StringComparison.Ordinal);
        Assert.Contains("Return defer if the requested evidence does not yet exist in a repository source line or recorded runtime file", prompt, StringComparison.Ordinal);
        Assert.Contains("you can read, or if answering requires collecting new evidence", prompt, StringComparison.Ordinal);
        Assert.Contains("Otherwise return kind answer with the recorded measured values or factual result inline", prompt, StringComparison.Ordinal);
        Assert.Contains("cite each supporting path:line or runtime file in evidenceReferences", prompt, StringComparison.Ordinal);
        Assert.Contains("Never invent a measurement", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("worker-spec-clarification")]
    [InlineData("planner-prerequisite-evidence")]
    [InlineData(null)]
    public void OtherQuestionsOmitProspectiveRules(string? forkKind)
    {
        var prompt = Render(forkKind);

        Assert.DoesNotContain(ConductorAuthorPrompt.ProspectiveAcceptanceEvidence, prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("defer", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("For a prospective acceptance-evidence request", prompt, StringComparison.Ordinal);
    }

    private static string Render(string? forkKind)
    {
        var item = new ConductorAuthorItem(OperatorAnswerTargetKind.HumanInput, "item", "goal", "question", forkKind);
        return ConductorAuthorPrompt.Render(new ConductorAuthorRoundInput(item, "brief", "spec", null));
    }
}
