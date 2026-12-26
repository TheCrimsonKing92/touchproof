using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each render uses only local immutable input.
public sealed class AuthorPrerequisiteEvidenceProcedureTests
{
    [Xunit.Fact]
    public void PlannerRequestIncludesEvidenceRules()
    {
        var prompt = Render("planner-prerequisite-evidence");

        Xunit.Assert.Contains(ConductorAuthorPrompt.PlannerPrerequisiteEvidence, prompt, StringComparison.Ordinal);
        Xunit.Assert.Contains("State the measured values or factual result inline", prompt, StringComparison.Ordinal);
        Xunit.Assert.Contains("cite each supporting path:line or runtime file in evidenceReferences", prompt, StringComparison.Ordinal);
        Xunit.Assert.Contains("Return ask-owner if answering would change what a criterion proves", prompt, StringComparison.Ordinal);
        Xunit.Assert.Contains("Never invent a measurement", prompt, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData("worker-spec-clarification")]
    [Xunit.InlineData(null)]
    public void OtherQuestionsOmitEvidenceRules(string? forkKind)
    {
        var prompt = Render(forkKind);

        Xunit.Assert.DoesNotContain(ConductorAuthorPrompt.PlannerPrerequisiteEvidence, prompt, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("Never invent a measurement", prompt, StringComparison.Ordinal);
    }

    private static string Render(string? forkKind)
    {
        var item = new ConductorAuthorItem(OperatorAnswerTargetKind.HumanInput, "item", "goal", "question", forkKind);
        return ConductorAuthorPrompt.Render(new ConductorAuthorRoundInput(item, "brief", "spec", null));
    }
}
