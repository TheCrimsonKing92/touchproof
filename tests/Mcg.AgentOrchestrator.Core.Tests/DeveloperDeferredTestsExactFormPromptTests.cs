using Mcg.AgentOrchestrator.Core;

public sealed class DeveloperDeferredTestsExactFormPromptTests
{
    private const string ExtraClassGuidance =
        "- You may name extra test classes for the conductor to run as `tests: deferred - ClassA, ClassB`.";

    [Theory]
    [InlineData(null)]
    [InlineData(TaskComplexity.Simple)]
    [InlineData(TaskComplexity.Complex)]
    public void DeveloperKeepsExistingRequirementsAndAllowsExtraTestClasses(TaskComplexity? complexity)
    {
        var instructions = complexity is null
            ? SdlcRolePromptRequirements.BuildPlainText(AgentRole.Developer)
            : SdlcRolePromptRequirements.BuildPlainText(AgentRole.Developer, complexity.Value);

        Assert.Equal(1, instructions.Split(ExtraClassGuidance, StringSplitOptions.None).Length - 1);
        var existingRequirements = complexity == TaskComplexity.Simple
            ? new[]
            {
                "- No edits: start `NO_CHANGE:` line with reason; report `tests: deferred` naming test classes for conductor.",
                "- First honor an eligible typed early-convergence decision for the exact candidate by returning its passed focused receipts without replaying history or manufacturing edits.",
                "- Keep edits scoped and report changed files plus behavior enabled.",
                "- Name the failing test in `tests: deferred`; never run tests.",
                "- Build changed projects with the worker build check.",
                "- Call out blockers or follow-up work explicitly."
            }
            : new[]
            {
                "- First honor eligible typed convergence for this candidate: return fresh passed focused receipts; clean worktree, no replay or invented edits.",
                "- No edits: start `NO_CHANGE:` line with reason; report `tests: deferred` naming test classes for conductor.",
                "- Implement only the requested behavior and keep edits scoped.",
                "- Name the failing test in `tests: deferred`; never run tests.",
                "- Report changed files and the behavior each change enables.",
                "- Build changed projects with the worker build check.",
                "- Leave follow-up work explicit when the orchestrator blocks the ideal path."
            };
        Assert.Contains("## Developer Requirements", instructions, StringComparison.Ordinal);
        foreach (var existing in existingRequirements)
            Assert.Contains(existing, instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void TesterPromptDoesNotIncludeDeveloperDeclarationGuidance() =>
        Assert.DoesNotContain(ExtraClassGuidance, SdlcRolePromptRequirements.BuildPlainText(AgentRole.Tester),
            StringComparison.Ordinal);
}
