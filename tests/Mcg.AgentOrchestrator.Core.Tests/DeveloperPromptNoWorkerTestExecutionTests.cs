using Mcg.AgentOrchestrator.Core;

// Parallel-safe: only reads requirement text; no shared resources or mutable state.
public sealed class DeveloperPromptNoWorkerTestExecutionTests
{
    private const string LineA =
        "- Do not run tests. The conductor runs focused tests.";
    private const string LineB =
        "- Build changed projects with the worker build check.";
    private const string LineC =
        "- After making all related edits, submit one combined worker build request covering those edits; keep its tool execution handle and wait on it. Treat worker_build_channel_wait or worker_build_channel_busy as a pending request from your own earlier invocation, not a compiler verdict, and do not start a second identical request.";

    [Theory]
    [InlineData(null)]
    [InlineData(TaskComplexity.Simple)]
    [InlineData(TaskComplexity.Complex)]
    public void BuildPlainText_DeveloperVariant_DefersTestExecution(TaskComplexity? complexity)
    {
        var instructions = complexity is null
            ? SdlcRolePromptRequirements.BuildPlainText(AgentRole.Developer)
            : SdlcRolePromptRequirements.BuildPlainText(AgentRole.Developer, complexity.Value);

        Assert.Equal(1, instructions.Split(LineA, StringSplitOptions.None).Length - 1);
        Assert.Equal(1, instructions.Split(LineB, StringSplitOptions.None).Length - 1);
        Assert.Equal(1, instructions.Split(LineC, StringSplitOptions.None).Length - 1);
        Assert.Contains(LineB + Environment.NewLine + LineC, instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("quote its assertion output", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("Run focused verification", instructions, StringComparison.Ordinal);
    }
}
