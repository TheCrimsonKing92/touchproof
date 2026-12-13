using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

[Xunit.Collection(TestCollections.GoalAcceptanceVerifier)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class GoalAcceptanceVerifierTestsRemoteFirstFocusedEvidenceOverdueTakeoverTests : RemoteFirstFocusedEvidenceFixture
{
    [Theory]
    [InlineData(0, 0, 400)]
    [InlineData(1, 2, 400)]
    [InlineData(3, 2, 500)]
    [InlineData(1, 3, 550)]
    [InlineData(3, 3, 550)]
    public async Task OverdueGroup_RunsLocallyWhileOtherGroupRemainsRemote(int localSamples, int remoteSamples, int deadlineSeconds)
    {
        using var scenario = new Scenario(this, $$"""
            {"version":1,"engine":{
                "infrastructureTestLanes":[{"name":"Alpha lane","filter":"FullyQualifiedName~AlphaTests","estimatedSerialSeconds":200}],
                "mtpInvocations":[{
                    "project":"{{Project}}",
                    "executablePathTemplate":"bin/{projectName}/{configuration}/{projectName}{executableExtension}",
                    "firewallExecutablePathTemplate":"bin/{projectName}/{configuration}/{projectName}.exe",
                    "arguments":["{executable}","--results-directory","{resultsDirectory}","--report-trx-filename","{trxFileName}"]
                }]
            },"checks":[],"forbiddenChangedPathGlobs":[]}
            """);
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
        Assert.True(FocusedEvidenceRequestResolver.TryBuildFocusedEvidenceChecks($"{Project}: AlphaTests",
            AcceptanceGateEngineSettings.Load(scenario.Root), scenario.Root, out var checks, out _, out var rejection),
            rejection.ToString());
        var alphaCheck = Assert.Single(checks);
        Assert.Equal(200, alphaCheck.EstimatedSerialSeconds);
        Assert.Equal(10, alphaCheck.TimeoutMinutes);
        var betaCheck = WithEstimate(FocusedCheck("BetaTests"), 1000);
        for (var index = 0; index < localSamples; index++)
        {
            var attempt = $"local-history-{index}";
            Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(scenario.Root, attempt,
                [new(attempt, "lane", "Fixtures.AlphaTests", 250)], 5, completed: true, passed: true));
        }
        Assert.Equal("--filter", alphaCheck.Arguments[^2]);
        var filter = alphaCheck.Arguments[^1];
        var lane = RemoteFocusedEvidenceShadow.LaneName(alphaCheck.Project!, filter);
        var binding = new RemoteLaneBinding("fixture-executor", lane, "commit", "tree", "main",
            GoalAcceptanceVerifier.ShortHash(filter), "manifest");
        for (var index = 0; index < remoteSamples; index++)
            RemoteExecutorHealthLedger.Append(scenario.LedgerPath, new(clock.GetUtcNow(), binding.ExecutorId,
                $"remote-history-{index}", lane, RemoteLaneOutcomeCode.Accepted, null, binding, binding, RemoteDurationSeconds: 275));

        var assignedAt = clock.GetUtcNow();
        var takingOver = new TaskCompletionSource<IReadOnlyList<Check>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var run = scenario.DirectAsync([alphaCheck, betaCheck], local: localChecks =>
        {
            takingOver.SetResult(localChecks);
            return Task.FromResult<IReadOnlyList<AcceptanceCheckResult>>(
                localChecks.Select(check => new AcceptanceCheckResult(check.Name, true, 0, null, ResultSummary: "local fixture")).ToArray());
        }, token: stop.Token);
        try
        {
            await Event(Task.WhenAll(alpha.Polled.Task, beta.Polled.Task), "both focused groups remotely active");
            Assert.False(takingOver.Task.IsCompleted);
            clock.Advance(deadlineSeconds);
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

        var deadline = Assert.Single(scenario.Progress, line =>
            line.StartsWith("PHASE_PROGRESS ") && line.Contains("phase=remote-lane-deadline ") &&
            line.Contains($"target=\"{alphaCheck.Name}\""));
        Assert.Contains($"deadline_at={assignedAt.AddSeconds(deadlineSeconds):O}", deadline);
    }

    private static Check WithEstimate(Check check, double estimate) => new()
    {
        Name = check.Name, Type = check.Type, Project = check.Project, Runner = check.Runner,
        Arguments = check.Arguments, IsFocusedEvidenceSelection = check.IsFocusedEvidenceSelection,
        FocusedEvidenceSelections = check.FocusedEvidenceSelections, EstimatedSerialSeconds = estimate, TimeoutMinutes = 40
    };
}
