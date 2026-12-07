using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

[Xunit.Collection(TestCollections.JobAccounting)]
public sealed class RemoteFirstFocusedEvidenceTestsRemoteFirstFocusedEvidenceOverdueTakeoverTests : RemoteFirstFocusedEvidenceFixture
{
    [Fact]
    public async Task OverdueGroup_RunsLocallyWhileOtherGroupRemainsRemote()
    {
        using var scenario = CreateScenario();
        scenario.Configure(slots: 2, lease: 3600);
        var clock = new RemoteLaneTakeoverGateFixture.TakeoverClock();
        scenario.Overrides.RemoteLaneTimeProviderForTests = clock;
        var alpha = new FakeRemoteLaneExecutor.Handle(clock.GetUtcNow());
        var beta = new FakeRemoteLaneExecutor.Handle(clock.GetUtcNow());
        var betaResult = new TaskCompletionSource<RemoteLaneResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Overrides.RemoteLaneExecutorForTests = new FakeRemoteLaneExecutor
        {
            Submit = (request, _) =>
            {
                if (request.Filter.EndsWith("AlphaTests", StringComparison.Ordinal))
                    return Task.FromResult(new RemoteLaneSubmission(alpha));
                scenario.Completion(request, change: result =>
                {
                    betaResult.TrySetResult(result);
                    return result;
                });
                return Task.FromResult(new RemoteLaneSubmission(beta));
            }
        };
        var alphaCheck = WithEstimate(FocusedCheck(), 100);
        var betaCheck = WithEstimate(FocusedCheck("BetaTests"), 600);
        var takingOver = new TaskCompletionSource<IReadOnlyList<Check>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var run = scenario.DirectAsync([alphaCheck, betaCheck], local: checks =>
        {
            takingOver.SetResult(checks);
            return Task.FromResult<IReadOnlyList<AcceptanceCheckResult>>(
                checks.Select(check => new AcceptanceCheckResult(check.Name, true, 0, null, ResultSummary: "local fixture")).ToArray());
        }, token: stop.Token);
        try
        {
            await Event(Task.WhenAll(alpha.Polled.Task, beta.Polled.Task), "both focused groups remotely active");
            Assert.False(takingOver.Task.IsCompleted);
            clock.Advance(300);
            await Event(takingOver.Task, "local takeover before beta remote completion");
            Assert.Same(alphaCheck, Assert.Single(await takingOver.Task));
            Assert.False(run.IsCompleted);
            await Event(alpha.Abandoned.Task, "overdue remote group cancelled");
            beta.Publish(await betaResult.Task);
            await Event(run, "both focused groups decided");
            var results = (await run).Results;
            Assert.Equal("local fixture", Assert.Single(results, result => result.Name == alphaCheck.Name).ResultSummary);
            Assert.StartsWith("remote-executor=", Assert.Single(results, result => result.Name == betaCheck.Name).ResultSummary!);
        }
        finally
        {
            await stop.CancelAsync();
            try { await Event(run, "focused evidence cleanup"); } catch (OperationCanceledException) { }
        }
    }

    private static Check WithEstimate(Check check, double estimate) => new()
    {
        Name = check.Name, Type = check.Type, Project = check.Project, Runner = check.Runner,
        Arguments = check.Arguments, IsFocusedEvidenceSelection = check.IsFocusedEvidenceSelection,
        FocusedEvidenceSelections = check.FocusedEvidenceSelections, EstimatedSerialSeconds = estimate, TimeoutMinutes = 40
    };
}
