using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using Poll = FakeSshRemoteLaneTransport.Poll;
using Probe = SshRemoteLaneHandleTestsQueuedLiveness.Probe;
using TransportFixture = SshRemoteLaneHandleTestsQueuedLiveness.Fixture;
using static SshRemoteLaneHandleTestsQueuedLiveness;

// Parallel-safe: per-test repositories and directories, fake SSH transport and manually advanced clocks.
public sealed class RemoteLaneLeaseFirstPollMissTests : RemoteFirstFocusedEvidenceFixture
{
    private const string SiblingAttempt = "sibling-attempt";

    [Fact]
    public async Task FirstPollMiss_HealthyPollsPastLease_Accepted()
    {
        await using var lane = new CoordinatorFixture();
        lane.SetPassingResult();
        await lane.Poll(new(null, "first-beat", Exit: 1, Stderr: "scp.exe: status.json: No such file or directory"),
            lane.Transport.Listed());
        await lane.DecideHealthy();

        foreach (var state in new[] { "preparing", "running" })
        {
            lane.Advance(20);
            await lane.Poll(Own(state, state), new(null));
            await lane.DecideHealthy();
        }
        for (var index = 1; index <= 5; index++)
        {
            lane.Advance(20);
            await lane.Poll(Sibling($"sibling-{index}"), lane.Transport.Listed("running"));
            await lane.DecideHealthy();
        }

        lane.Advance(20);
        await lane.Poll(CompletedPoll(lane.Request), new(null));
        var outcome = await lane.Finish();
        Assert.NotNull(outcome.Accepted);
        Assert.True(outcome.Accepted.Passed);
        var row = Assert.Single(lane.Rows());
        Assert.Equal(RemoteLaneOutcomeCode.Accepted, row.Outcome);
        Assert.Equal(9, row.Attempt!.Poll!.PollCount);
        Assert.Equal(1, row.Attempt.Poll.FailedPollCount);
        Assert.DoesNotContain(lane.Transport.Fake.Calls, call => call.Arguments[^1].EndsWith(".cancel", StringComparison.Ordinal));
    }

    private const string PassingTrx = """
            <TestRun>
              <TestDefinitions>
                <UnitTest id="test-1" name="LaneTests.Passes"><TestMethod className="LaneTests" name="Passes" /></UnitTest>
              </TestDefinitions>
              <Results><UnitTestResult testId="test-1" testName="LaneTests.Passes" outcome="Passed" /></Results>
              <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" /></ResultSummary>
            </TestRun>
            """;

    [Theory]
    [InlineData(4)]
    [InlineData(10)]
    public async Task SiblingStatusAfterOwnBeat_ListedRunning_StaysAlive(int polls)
    {
        await using var lane = new CoordinatorFixture();
        await lane.Poll(Own("running", "own-beat"), new(null));
        await lane.DecideHealthy();
        var ownAt = lane.Now;

        for (var index = 1; index <= polls; index++)
        {
            lane.Advance(40);
            await lane.Poll(Sibling($"sibling-{index}"), lane.Transport.Listed("running"));
            Assert.Equal(lane.Now, lane.Transport.Handle.NewestHeartbeat);
            var poll = lane.Transport.Handle.Snapshot().Poll;
            Assert.Equal(ownAt, poll.LastHeartbeatChangeAt);
            Assert.Equal(index, poll.QueueWait!.ListedProbes);
            await lane.DecideHealthy();
            Assert.Empty(lane.Rows());
        }

        var lastListing = lane.Now;
        lane.Advance(60);
        await lane.Poll(Sibling("no-more-listing"), Unlisted(lane.Transport));
        await lane.DecideHealthy();
        lane.Advance(1);
        var decision = await lane.Expire();
        Assert.Equal(lastListing, decision.EffectiveHeartbeat);
        Assert.Equal(TimeSpan.FromSeconds(61), decision.HeartbeatAge);
        Assert.Contains("queue-wait=sibling-status-not-listed", Assert.Single(lane.Rows()).Reason);
    }

    [Theory]
    [InlineData("unlisted")]
    [InlineData("stale")]
    [InlineData("sibling-heartbeat-only")]
    public async Task SiblingStatusAfterOwnBeat_NoValidSignal_Expires(string signal)
    {
        await using var lane = new CoordinatorFixture();
        await lane.Poll(Own("running", "own-beat"), new(null));
        await lane.DecideHealthy();
        var ownAt = lane.Now;

        lane.Advance(40);
        await lane.Poll(Sibling("sibling-1"), InvalidSignal());
        await lane.DecideHealthy();
        lane.Advance(21);
        await lane.Poll(Sibling("sibling-2"), InvalidSignal());
        var decision = await lane.Expire();

        Assert.Equal(ownAt, decision.EffectiveHeartbeat);
        Assert.Equal(TimeSpan.FromSeconds(61), decision.HeartbeatAge);
        Assert.Equal(0, decision.Snapshot!.Poll.QueueWait!.ListedProbes);

        Probe InvalidSignal() => signal switch
        {
            "unlisted" => Unlisted(lane.Transport),
            "stale" => lane.Transport.Listed("running", offset: -121),
            "sibling-heartbeat-only" => TransportFixture.Unreadable("failed"),
            _ => throw new ArgumentOutOfRangeException(nameof(signal))
        };
    }

    [Fact]
    public async Task ZeroFailedPolls_LeaseReason_CarriesQueueWait()
    {
        const string expected = "lease-expired failed-polls=0/1 queue-wait=not-listed listed-probes=0/1 own-heartbeat=unseen";
        await using var lane = new CoordinatorFixture();
        await lane.Poll(Sibling("sibling-1"), Unlisted(lane.Transport));
        lane.Advance(61);
        var decision = await lane.Expire();
        Assert.Equal(0, decision.Snapshot!.Poll.FailedPollCount);

        using var focused = CreateScenario();
        focused.Configure(lease: 5);
        await using var transport = new TransportFixture();
        await transport.Submit();
        await transport.WaitForPollStart();
        await transport.Poll(Sibling("sibling-1"), Unlisted(transport));
        Assert.Equal(0, transport.Handle.Snapshot().Poll.FailedPollCount);
        await transport.WaitForPollStart();
        transport.Fake.Clock.Advance(TimeSpan.FromSeconds(6));
        await transport.Poll(Sibling("sibling-2"), Unlisted(transport));
        await transport.WaitForPollStart();
        await transport.Poll(Sibling("sibling-3"), Unlisted(transport));
        focused.Overrides.RemoteLaneExecutorForTests = new FakeRemoteLaneExecutor
        {
            Submit = (_, _) =>
            {
                focused.Clock.Advance(TimeSpan.FromSeconds(6));
                return Task.FromResult(new RemoteLaneSubmission(transport.Handle));
            }
        };

        var result = await Completed(focused.DirectAsync([FocusedCheck()], token: TestContext.Current.CancellationToken),
            "focused lease expiry and local fallback");
        Assert.Equal("local-passed", Assert.Single(result.Results).OutputTail);
        var focusedRow = Assert.Single(focused.Health());
        Assert.Equal(RemoteLaneOutcomeCode.LeaseExpired, focusedRow.Outcome);
        Assert.Equal(expected, Assert.Single(lane.Rows()).Reason);
        Assert.Equal("remote-first-fallback: lease-expired failed-polls=0/3 queue-wait=not-listed listed-probes=0/3 own-heartbeat=unseen",
            focusedRow.Reason);
        Assert.Equal(3, focusedRow.Attempt!.LeaseDecision!.Snapshot!.Poll.Count);
    }

    internal static Poll Own(string state, string beat) => new(FakeSshRemoteLaneTransport.Status(state), beat);

    private static Poll Sibling(string beat) => new(new()
    {
        ["attemptId"] = SiblingAttempt, ["state"] = "running"
    }, beat);

    private static Probe Unlisted(TransportFixture transport) => new(TransportFixture.State(
        transport.Fake.Clock.GetUtcNow(),
        [SiblingAttempt + "-" + SshRemoteLaneExecutor.LaneKey(FakeSshRemoteLaneTransport.Request.Lane)], []));

    internal static Poll CompletedPoll(RemoteLaneRequest request, string heartbeat = "completed-beat") => new(new()
    {
        ["attemptId"] = request.AttemptId, ["state"] = "completed", ["executorId"] = request.ExecutorId,
        ["lane"] = request.Lane, ["filterHash"] = request.FilterHash, ["commitSha"] = request.VerifyingCommitSha,
        ["treeSha"] = request.CandidateTreeSha, ["mainSha"] = request.MainSha, ["manifestIdentity"] = request.ManifestIdentity,
        ["testSettings"] = request.TestSettings, ["exitCode"] = 0, ["trx"] = new[] { FakeSshRemoteLaneTransport.RunnerTrxOne }
    }, heartbeat);

    internal sealed class CoordinatorFixture : IAsyncDisposable
    {
        internal readonly TransportFixture Transport;
        private readonly CancellationTokenSource _stop = new();
        private readonly RemoteLaneCoordinator _coordinator;
        private readonly TaskCompletionSource<RemoteLaneGatedDecisionHandle> _submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task<RemoteLaneOutcome> _run;
        private readonly FakeRemoteLaneExecutor _executor;

        internal CoordinatorFixture(bool usePollEvidence = false, bool probe = true)
        {
            Transport = new(probe);
            var template = FakeSshRemoteLaneTransport.Request;
            var check = new Check
            {
                Name = template.Lane, Type = "dotnet-test", Project = AcceptancePolicyShardPlanner.InfrastructureTestsProject,
                Arguments = ["--filter", template.Filter]
            };
            _executor = new FakeRemoteLaneExecutor
            {
                Submit = async (request, token) =>
                {
                    var submission = await Transport.Executor.SubmitAsync(request, token);
                    Transport.Fake.Handle = Assert.IsType<SshRemoteLaneHandle>(submission.Handle);
                    var gate = new RemoteLaneGatedDecisionHandle(Transport.Handle, _stop.Token);
                    _submitted.SetResult(gate);
                    return submission with { Handle = usePollEvidence ? new EvidenceHandle(Transport.Handle, gate) : gate };
                }
            };
            _coordinator = new(new([Transport.Entry], [template.Lane], null),
                new RemoteLaneCandidateIdentity(template.AttemptId, template.GoalId, template.VerifyingCommitSha,
                    template.CandidateTreeSha, template.MainSha, template.ManifestIdentity),
                Transport.Fake.Root, Path.Combine(Transport.Fake.Root, "attempt", "result"), _executor,
                Transport.Fake.Clock, TimeSpan.Zero, null);
            Assert.True(_coordinator.IsEligible(check));
            Assert.Equal(Transport.Entry, _coordinator.TryClaimIdleExecutor());
            _run = Task.Run(() => _coordinator.RunRemoteAsync(check, Transport.Entry,
                TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), _stop.Token));
        }

        internal DateTimeOffset Now => Transport.Fake.Clock.GetUtcNow();
        internal async Task WaitForPollStart()
        {
            await Completed(_submitted.Task, "SSH handle submitted");
            await Transport.WaitForPollStart();
        }

        internal void SetPassingResult() => Transport.Fake.FetchContents[FakeSshRemoteLaneTransport.RunnerTrxOne] = PassingTrx;
        internal RemoteLaneRequest Request => Assert.Single(_executor.Requests);
        internal void Advance(int seconds) => Transport.Fake.Clock.Advance(TimeSpan.FromSeconds(seconds));
        internal IReadOnlyList<RemoteExecutorHealthRecord> Rows() =>
            RemoteExecutorHealthLedger.ReadAll(RemoteExecutorHealthLedger.ResolveStorePath(Transport.Fake.Root));

        internal async Task Poll(Poll poll, Probe? probe = null)
        {
            await Completed(_submitted.Task, "SSH handle submitted");
            await Transport.Poll(poll, probe ?? new(null));
        }

        internal async Task DecideHealthy()
        {
            var gate = await Completed(_submitted.Task, "SSH handle submitted");
            await gate.Permit.Writer.WriteAsync(true);
            var decision = gate.Decisions.Reader.ReadAsync(_stop.Token).AsTask();
            if (await Completed(Task.WhenAny(decision, _run), "coordinator decision or terminal outcome") == _run)
            {
                await _run;
                Assert.Fail($"Lane terminated before the next poll with {Assert.Single(Rows()).Outcome}.");
            }
            await decision;
        }

        internal async Task<RemoteLaneOutcome> Finish()
        {
            var gate = await Completed(_submitted.Task, "SSH handle submitted");
            await gate.Permit.Writer.WriteAsync(true);
            return await Completed(_run, "terminal coordinator outcome");
        }

        internal async Task<RemoteLaneLeaseDecision> Expire()
        {
            Assert.Null((await Finish()).Accepted);
            var row = Assert.Single(Rows());
            Assert.Equal(RemoteLaneOutcomeCode.LeaseExpired, row.Outcome);
            return Assert.IsType<RemoteLaneLeaseDecision>(row.Attempt!.LeaseDecision);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await Completed(_run, "coordinator stopped during cleanup"); }
            catch (OperationCanceledException) { }
            _coordinator.Dispose();
            if (Transport.Fake.Handle?.QueuedJobCancellation is { } cancelled)
                await Completed(cancelled.ContinueWith(completed => { completed.GetAwaiter().GetResult(); return true; },
                    TaskScheduler.Default), "queued job cancellation completed");
            await Transport.DisposeAsync();
            _stop.Dispose();
        }
    }

    internal sealed class EvidenceHandle(SshRemoteLaneHandle inner, RemoteLaneGatedDecisionHandle gate)
        : IRemoteLaneHandle, IRemoteLaneLeaseEvidenceSource, IRemoteLaneAttemptDiagnosticsSource, IRemoteLaneQueuedJobCancellation,
            IRemoteLaneIgnoredTrxSource
    {
        public DateTimeOffset? NewestHeartbeat => gate.NewestHeartbeat;
        public bool HasStartedExecution => inner.HasStartedExecution;
        public TimeSpan? ExecutionElapsed => inner.ExecutionElapsed;
        public IReadOnlyList<string> IgnoredTrx => inner.IgnoredTrx;
        public RemoteLaneResult? TryGetResult() => gate.TryGetResult();
        public RemoteLaneLeaseVerdict EvaluateLease(DateTimeOffset heartbeat, TimeSpan lease) => inner.EvaluateLease(heartbeat, lease);
        public RemoteLaneHandleDiagnostics Snapshot() => inner.Snapshot();
        public Task<RemoteLaneRunnerLogCapture> CaptureRunnerLogAsync(CancellationToken token) => inner.CaptureRunnerLogAsync(token);
        public void Abandon() => inner.Abandon();
        public void RequestQueuedJobCancellation() => inner.RequestQueuedJobCancellation();
        public Task<TimeSpan?> ReadCanceledExecutionElapsedAsync() => inner.ReadCanceledExecutionElapsedAsync();
    }
}
