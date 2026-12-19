using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: every scenario owns its repository, storage roots and coordinator.
public sealed class AcceptanceCohortWorkflowVerifierStartDeclinedTests : AcceptanceCohortWorkflowBackgroundSupport
{
    [Fact]
    public async Task EnvironmentHoldReportsFirstTickDecisionAndCompletedTask()
    {
        var runner = new EnvironmentContractTestFixture.Runner();
        VerifierStartHookContext? hookContext = null;
        var failure = Assert.ThrowsAny<Exception>(() => AssertLongTrainGateLandsBothGoals(
            beforeVerifierStart: async context =>
            {
                hookContext = context;
                await context.FirstTickProgressLines;
                context.Driver.EnvironmentGate = new(context.Kernel, "project", Path.GetTempPath(),
                    () => EnvironmentContractTestFixture.Contract, runner, _ => EnvironmentContractTestFixture.Environment());
            }));

        Assert.NotNull(hookContext);
        var goals = hookContext.Kernel.Goals;
        Assert.Equal(2, goals.Count);
        Assert.All(goals, goal => Assert.Equal(EnvironmentHold.State, goal.CurrentHold?.State));

        var progressLines = await hookContext.FirstTickProgressLines;
        var trainLine = Assert.Single(progressLines, line =>
            line.StartsWith("ACCEPTANCE_TRAIN tick=", StringComparison.Ordinal) &&
            line.Contains("outcome=inflight", StringComparison.Ordinal));
        Assert.All(goals, goal => Assert.Contains(goal.Id.Value[..8], trainLine, StringComparison.Ordinal));

        const string startFailure = "The controlled train verifier did not start.";
        Exception? diagnostic = failure;
        while (diagnostic is not null && !diagnostic.Message.Contains(startFailure, StringComparison.Ordinal))
            diagnostic = diagnostic.InnerException;

        Assert.NotNull(diagnostic);
        Assert.Contains(string.Join(Environment.NewLine, progressLines), diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("start_callback_invoked=true", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("background_task=completed", diagnostic.Message, StringComparison.Ordinal);
    }
}
