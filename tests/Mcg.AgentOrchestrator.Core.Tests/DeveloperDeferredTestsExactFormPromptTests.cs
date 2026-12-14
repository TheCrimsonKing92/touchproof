using Mcg.AgentOrchestrator.Core;

public sealed class DeveloperDeferredTestsExactFormPromptTests
{
    private const string ExtraClassGuidance =
        "- Extra classes (optional): `tests: deferred - ClassA, ClassB`.";
    private const string BuildRequestGuidance =
        "- After making all related edits, submit one combined worker build request covering those edits; keep its tool execution handle and wait on it. Treat worker_build_channel_wait or worker_build_channel_busy as a pending request from your own earlier invocation, not a compiler verdict, and do not start a second identical request.";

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
                "- Do not run tests. The conductor runs focused tests.",
                "- Build changed projects with the worker build check.",
                BuildRequestGuidance,
                "- Call out blockers or follow-up work explicitly."
            }
            : new[]
            {
                "- First honor eligible typed convergence for this candidate: return fresh passed focused receipts; clean worktree, no replay or invented edits.",
                "- No edits: start `NO_CHANGE:` line with reason; report `tests: deferred` naming test classes for conductor.",
                "- Implement only the requested behavior and keep edits scoped.",
                "- Do not run tests. The conductor runs focused tests.",
                "- Report changed files and the behavior each change enables.",
                "- Build changed projects with the worker build check.",
                BuildRequestGuidance,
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
