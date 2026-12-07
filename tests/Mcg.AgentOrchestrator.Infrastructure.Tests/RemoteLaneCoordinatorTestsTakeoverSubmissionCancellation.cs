using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static SshRemoteLaneHandleTestsQueuedLiveness;

// Parallel safe: fixture-owned transport, clock, occupancy locks and timing sink.
public sealed class RemoteLaneCoordinatorTestsTakeoverSubmissionCancellation
{
    [Xunit.Fact]
    public async Task GateCancellationDuringSubmission_RecordsRemoteExecutionTime()
    {
        await using var transport = new Fixture(probe: false);
        using var stop = new CancellationTokenSource();
        var submitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        const int terminalSeconds = 3;
        transport.Fake.ExecutionSecondsAfterCancellation = terminalSeconds;
        transport.Fake.InterceptSubmission = (args, token) => args.Contains("schtasks") ? AwaitCancellation(token) : null;

        var request = FakeSshRemoteLaneTransport.Request;
        var check = new Check
        {
            Name = request.Lane,
            Type = "dotnet-test",
            Project = AcceptancePolicyShardPlanner.InfrastructureTestsProject,
            Arguments = ["--filter", request.Filter]
        };
        using var coordinator = new RemoteLaneCoordinator(new([transport.Entry], [check.Name], null),
            new RemoteLaneCandidateIdentity(request.AttemptId, request.GoalId, request.VerifyingCommitSha,
                request.CandidateTreeSha, request.MainSha, request.ManifestIdentity),
            transport.Fake.Root, Path.Combine(transport.Fake.Root, "attempt", "result"), transport.Executor,
            transport.Fake.Clock, TimeSpan.Zero, null);
        Assert.True(coordinator.IsEligible(check));
        Assert.Equal(transport.Entry, coordinator.TryClaimIdleExecutor());

        var timeout = TimeSpan.FromMinutes(10);
        var takeover = new RemoteLaneTakeover(transport.Fake.Clock, timeout, (_, _, _, _) => { }, stop.Token);
        var timings = new List<AcceptanceLaneDurationStore.ExecutionTiming>();
        var run = coordinator.RunRemoteAsync(check, transport.Entry, timeout, timeout, takeover.RemoteToken,
            takeover: takeover, recordTiming: timings.Add);
        try
        {
            await Completed(submitted.Task, "queued job reached the remote trigger");
            await stop.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Completed(run, "remote submission canceled"));
            Assert.Equal(RemoteLaneExecution.None, takeover.Winner);
            Assert.Equal(new AcceptanceLaneDurationStore.ExecutionTiming(TimeSpan.FromSeconds(terminalSeconds), "canceled", "remote"),
                Assert.Single(timings));
        }
        finally
        {
            await stop.CancelAsync();
            takeover.ReleaseRemote();
        }

        async Task<GoalAcceptanceVerifier.CommandResult> AwaitCancellation(CancellationToken token)
        {
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => canceled.TrySetResult(true));
            submitted.SetResult(true);
            await canceled.Task;
            token.ThrowIfCancellationRequested();
            return new(1, "");
        }
    }
}
