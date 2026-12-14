using Mcg.AgentOrchestrator.Core;

// Parallel-safe: only builds and filters in-memory requirement lists.
public sealed class DeveloperBuildRequestPromptTests
{
    private const string BuildLine = "- Build changed projects with the worker build check.";
    private const string ContinuationLine =
        "- After making all related edits, submit one combined worker build request covering those edits; keep its tool execution handle and wait on it. Treat worker_build_channel_wait or worker_build_channel_busy as a pending request from your own earlier invocation, not a compiler verdict, and do not start a second identical request.";
    private const string GoBuildLine = "- Run the Go commands listed in the Standing Rules.";
    private const string NeutralBuildLine = "- Build and test with the commands in the Standing Rules.";

    [Theory]
    [InlineData(null)]
    [InlineData(TaskComplexity.Complex)]
    [InlineData(TaskComplexity.Simple)]
    public void Dotnet_ContinuesBuildLineWithOneCombinedRequest(TaskComplexity? complexity)
    {
        var input = complexity is null
            ? SdlcRolePromptRequirements.Build(AgentRole.Developer)
            : SdlcRolePromptRequirements.Build(AgentRole.Developer, complexity.Value);
        var lines = RoleRequirementStackGuidance.Apply(input, ProjectStack.Dotnet);

        Assert.Same(input, lines);
        Assert.Single(lines, line => line == BuildLine);
        Assert.Single(lines, line => line == ContinuationLine);
        var buildIndex = Array.IndexOf(lines.ToArray(), BuildLine);
        Assert.Equal(ContinuationLine, lines[buildIndex + 1]);
    }

    [Theory]
    [InlineData(TaskComplexity.Complex, ProjectStack.Go, GoBuildLine)]
    [InlineData(TaskComplexity.Simple, ProjectStack.Go, GoBuildLine)]
    [InlineData(TaskComplexity.Complex, null, NeutralBuildLine)]
    [InlineData(TaskComplexity.Simple, null, NeutralBuildLine)]
    public void ForeignStack_ReplacesBuildLineAndOmitsContinuation(
        TaskComplexity complexity, ProjectStack? stack, string expectedBuildLine)
    {
        var input = SdlcRolePromptRequirements.Build(AgentRole.Developer, complexity);
        Assert.Contains(ContinuationLine, input);

        var lines = RoleRequirementStackGuidance.Apply(input, stack);

        Assert.Single(lines, line => line == expectedBuildLine);
        Assert.DoesNotContain(BuildLine, lines);
        Assert.DoesNotContain(ContinuationLine, lines);
        Assert.DoesNotContain(lines, line => line.Contains("worker_build_channel", StringComparison.Ordinal));
    }
}
