using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static GoalAcceptanceVerifierDotnetBuildSlotTestsLaneEarlyStop;

[Xunit.Collection(TestCollections.GoalAcceptanceLaneScheduling)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class AcceptanceFailureTimelineTests : GoalAcceptanceVerifierDotnetBuildSlotTests
{
    [Xunit.Fact]
    public async Task ConfirmedFailure_PersistsLaneAndAttemptTimelineOnAttemptRecord()
    {
        var run = await RunGateAsync(laneCount: 2, fails: true);

        Assert.False(run.Result.Passed);
        var receipt = StopReceipt(run.Result);
        var timeline = Assert.IsType<AcceptanceFailureTimeline>(run.Attempt.FailureTimeline);
        Assert.Equal(run.Attempt.AttemptId, timeline.AttemptId);
        Assert.Equal(2, timeline.Lanes.Count);
        Assert.Contains($"confirming_lane=\"{timeline.ConfirmingLane}\"", receipt.ResultSummary);
        var failing = Assert.Single(timeline.Lanes, lane => lane.Lane == timeline.ConfirmingLane);
        var sibling = Assert.Single(timeline.Lanes, lane => lane.Lane != timeline.ConfirmingLane);
        Assert.Equal(sibling.Lane, Lane(Assert.Single(run.Cancelled)));
        Assert.Null(sibling.FirstRedSeconds);
        Assert.Null(sibling.ConfirmedSeconds);

        foreach (var lane in timeline.Lanes)
        {
            Assert.True(Offset(lane.ReadySeconds) <= Offset(lane.StartedSeconds));
            Assert.True(Offset(lane.StartedSeconds) <= Offset(failing.FirstRedSeconds));
            Assert.Contains(run.Attempt.LaneWaits!.Where(row => row.Lane == lane.Lane).SelectMany(row => row.Measurements),
                measurement => measurement.Stage == "admitted-to-execution" &&
                    measurement.ClockDomain == timeline.ClockDomain && measurement.EndSeconds == lane.StartedSeconds);
        }

        Assert.True(Offset(failing.FirstRedSeconds) <= Offset(failing.ConfirmedSeconds));
        Assert.True(Offset(failing.ConfirmedSeconds) <= Offset(timeline.CancellationSeconds));
        Assert.True(Offset(timeline.CancellationSeconds) <= Offset(sibling.ExitSeconds));
        Assert.Equal(Math.Max(Offset(failing.ExitSeconds), Offset(sibling.ExitSeconds)), Offset(timeline.LastChildExitSeconds));
    }

    [Xunit.Fact]
    public async Task PassingAttempt_RecordsReadyAndStartOnly_AndKeepsSelectedSetAndObligations()
    {
        var captured = await RunGateAsync(laneCount: 2, fails: false);
        var disabled = await RunGateAsync(laneCount: 2, fails: false, capture: false);

        Assert.True(captured.Result.Passed, captured.Result.OutputTail);
        Assert.True(disabled.Result.Passed, disabled.Result.OutputTail);
        Assert.Null(disabled.Attempt.FailureTimeline);
        Assert.NotEmpty(disabled.Attempt.LaneWaits!);
        var timeline = Assert.IsType<AcceptanceFailureTimeline>(captured.Attempt.FailureTimeline);
        Assert.Equal(new[] { Lane(0), Lane(1) }, timeline.Lanes.Select(lane => lane.Lane));
        Assert.All(timeline.Lanes, lane =>
        {
            Assert.True(Offset(lane.ReadySeconds) <= Offset(lane.StartedSeconds));
            Assert.Null(lane.FirstRedSeconds);
            Assert.Null(lane.ConfirmedSeconds);
        });
        Assert.Null(timeline.ConfirmingLane);
        Assert.Null(timeline.CancellationSeconds);
        Assert.Equal(CheckResults(disabled.Result), CheckResults(captured.Result));
        Assert.Equal(disabled.Admitted.Order(), captured.Admitted.Order());
        Assert.NotEmpty(captured.Result.RequiredTestCheckNames);
        Assert.Equal(disabled.Result.RequiredTestCheckNames.Order(), captured.Result.RequiredTestCheckNames.Order());
        Assert.Equal(disabled.Result.RequiredCrosswalkChecks, captured.Result.RequiredCrosswalkChecks);
    }

    [Xunit.Fact]
    public async Task AttemptRecord_RoundTripsTimeline_AndLegacyRecordYieldsNoTimeline()
    {
        await using var fixture = new AcceptanceLaneWaitArtifactFixture();
        var waits = new AcceptanceLaneWaitOccurrence[]
        {
            new(fixture.Attempt.AttemptId, "occurrence", "lane", "local", 0, "invocation",
                ["ready-to-admitted"], [new("ready-to-admitted", "all-local-grants", "local-monotonic", 1, "clock", 0, 1)])
        };
        var lane = new AcceptanceFailureTimelineLane("lane", "local", 0, 2, 3, 4, 5);
        var timeline = new AcceptanceFailureTimeline(fixture.Attempt.AttemptId, "clock", "lane", 6, 5, [lane]);
        var coordinator = Coordinator(fixture);
        coordinator.PersistLaneWaits(fixture.Attempt, waits, timeline);

        var payload = File.ReadAllText(fixture.Attempt.MetadataPath);
        var persisted = ReadAttempt(payload);
        var observed = Assert.IsType<AcceptanceFailureTimeline>(persisted.FailureTimeline);
        Assert.Equal(timeline, observed with { Lanes = timeline.Lanes });
        Assert.Equal(lane, Assert.Single(observed.Lanes));
        AssertWaits(waits, persisted);

        var document = JsonNode.Parse(payload)!.AsObject();
        Assert.True(document.Remove("failureTimeline"));
        var legacy = ReadAttempt(document.ToJsonString());
        Assert.Null(legacy.FailureTimeline);
        AssertWaits(waits, legacy);

        document["failureTimeline"] = JsonNode.Parse("""{"attemptId":"attempt","clockDomain":"clock","lanes":42}""");
        var damaged = ReadAttempt(document.ToJsonString());
        Assert.Null(damaged.FailureTimeline);
        AssertWaits(waits, damaged);

        coordinator.PersistLaneWaits(fixture.Attempt, waits, timeline with { CancellationSeconds = double.NaN });
        var failedWrite = ReadAttempt(File.ReadAllText(fixture.Attempt.MetadataPath));
        Assert.Null(failedWrite.FailureTimeline);
        AssertWaits(waits, failedWrite);
    }

    [Xunit.Fact]
    public async Task ThrowingTimelineCapture_LeavesGateResultStopAndAdmissionOrderUnchanged()
    {
        var calls = 0;
        var captured = await RunGateAsync(laneCount: 3, fails: true);
        var throwing = await RunGateAsync(laneCount: 3, fails: true, fault: () =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("Injected timeline capture failure.");
        });

        Assert.True(calls > 1);
        Assert.NotNull(captured.Attempt.FailureTimeline);
        Assert.Null(throwing.Attempt.FailureTimeline);
        Assert.NotEmpty(throwing.Attempt.LaneWaits!);
        Assert.False(captured.Result.Passed);
        Assert.Equal(captured.Result.Passed, throwing.Result.Passed);
        Assert.Equal(captured.Result.ExitCode, throwing.Result.ExitCode);
        Assert.Equal(CheckResults(captured.Result), CheckResults(throwing.Result));
        var stop = StopReceipt(captured.Result).ResultSummary;
        Assert.Contains("lanes_stopped=2", stop);
        Assert.Equal(stop, StopReceipt(throwing.Result).ResultSummary);
        Assert.Single(captured.Cancelled);
        Assert.Equal(captured.Cancelled, throwing.Cancelled);
        Assert.Equal(2, captured.Admitted.Length);
        Assert.Equal(captured.Admitted, throwing.Admitted);
    }

    [Xunit.Fact]
    public async Task CancelledNonpartitionCheck_PersistsStartedLaneExit()
    {
        await using var fixture = new AcceptanceLaneWaitArtifactFixture();
        await using var owner = TimelineOwner(fixture);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var started = Signal();
        var overrides = new GoalAcceptanceVerifierTestOverrides
        {
            ShardPermitRootForTests = fixture.Root,
            ResolveGateShardBudgetForTests = () => 1
        };
        var verifier = new GoalAcceptanceVerifier(overrides, async (string[] args, string _, CancellationToken token) =>
        {
            Assert.Equal("test", args[1]);
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { fixture.Clock.Advance(4); }
            return new(0, string.Empty);
        }, fixture.Clock);
        var check = new GoalAcceptanceVerifier.AcceptanceManifestCheck
        {
            Name = "core tests", Type = "dotnet-test", Runner = "vstest", Project = "tests/Core.Tests.csproj"
        };

        var invocation = verifier.RunInvocationForOwnerTestsAsync(owner, owner.CreateInvocation(check.Name),
            check, fixture.Root, cancellation.Token);
        try { await Event(started.Task, "nonpartition test runner started", cancellation.Token); }
        finally { await cancellation.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation);
        await owner.DisposeAsync();

        var timeline = PersistedTimeline(fixture);
        var lane = Assert.Single(timeline.Lanes);
        Assert.Equal(check.Name, lane.Lane);
        Assert.Equal("local", lane.Route);
        Assert.Equal(4d, Offset(lane.ExitSeconds) - Offset(lane.StartedSeconds));
        Assert.Equal(lane.ExitSeconds, timeline.LastChildExitSeconds);
        Assert.Null(timeline.CancellationSeconds);
    }

    [Xunit.Fact]
    public async Task SerialPartitions_PersistLaneAndLastChildExit()
    {
        var run = await RunGateAsync(laneCount: 2, fails: false, concurrency: 1);

        Assert.True(run.Result.Passed, run.Result.OutputTail);
        Assert.Empty(run.Admitted);
        var timeline = Assert.IsType<AcceptanceFailureTimeline>(run.Attempt.FailureTimeline);
        Assert.Equal(new[] { Lane(0), Lane(1) }, timeline.Lanes.Select(lane => lane.Lane));
        Assert.All(timeline.Lanes, lane =>
        {
            Assert.Equal("local", lane.Route);
            Assert.True(Offset(lane.StartedSeconds) <= Offset(lane.ExitSeconds));
        });
        Assert.Equal(timeline.Lanes.Max(lane => Offset(lane.ExitSeconds)), Offset(timeline.LastChildExitSeconds));
    }

    [Xunit.Fact]
    public async Task UnadoptedRemoteOffer_PersistsExitAfterDrain()
    {
        await using var fixture = new AcceptanceLaneWaitArtifactFixture();
        await using var owner = TimelineOwner(fixture);
        var check = RemoteLaneCostTestFixture.Lane("Unadopted");
        var entry = new RemoteLaneExecutorEntry("executor", 60);
        var executor = new FakeRemoteLaneExecutor
        {
            Submit = async (_, token) =>
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { fixture.Clock.Advance(4); }
                return new(null, "unavailable");
            }
        };
        using var coordinator = new RemoteLaneCoordinator(new([entry], [check.Name], null),
            new RemoteLaneCandidateIdentity(fixture.Attempt.AttemptId, "goal", "commit", "tree", "main", "manifest"),
            fixture.Root, fixture.Prefix, executor, fixture.Clock, TimeSpan.FromMilliseconds(1), null)
        {
            WaitCollector = owner.GetLaneWaitCollector(fixture.Clock)
        };
        var context = new RemoteLaneEarlyOffer.Context(_ => true, null,
            _ => TimeSpan.FromMinutes(40), _ => TimeSpan.FromMinutes(20), null, fixture.Clock);
        var token = TestContext.Current.CancellationToken;
        await using (var offers = RemoteLaneEarlyOffer.For(coordinator))
        {
            Assert.Same(offers, offers.Start(false, [check], context, token));
            await Event(executor.Submitted.Task, "early remote submission started", token);
            await Event(offers.OfferPassCompleted, "early offer registered for drain", token);
        }
        await owner.DisposeAsync();

        var timeline = PersistedTimeline(fixture);
        var lane = Assert.Single(timeline.Lanes);
        Assert.Equal(check.Name, lane.Lane);
        Assert.Equal("remote", lane.Route);
        Assert.Equal(4d, Offset(lane.ExitSeconds) - Offset(lane.StartedSeconds));
        Assert.Equal(lane.ExitSeconds, timeline.LastChildExitSeconds);
        Assert.Null(timeline.CancellationSeconds);
    }

    private static AcceptanceAttemptExecutionOwner TimelineOwner(AcceptanceLaneWaitArtifactFixture fixture)
    {
        var coordinator = Coordinator(fixture);
        return new(fixture.Owner.Identity, new AcceptanceGateEngineSettings(), options: new()
        {
            LaneWaitTimelineSink = (waits, timeline) => coordinator.PersistLaneWaits(fixture.Attempt, waits, timeline)
        });
    }

    private static AcceptanceFailureTimeline PersistedTimeline(AcceptanceLaneWaitArtifactFixture fixture) =>
        Assert.IsType<AcceptanceFailureTimeline>(ReadAttempt(File.ReadAllText(fixture.Attempt.MetadataPath)).FailureTimeline);

    private async Task<GateRun> RunGateAsync(int laneCount, bool fails, bool capture = true, Action? fault = null, int concurrency = 2)
    {
        var root = CreateManifestWorkspace("""{"version":1,"checks":[],"forbiddenChangedPathGlobs":[]}""");
        try
        {
            ConfigureWorkspace(root, laneCount, concurrency);
            TestOverrides.ResolveShardCoreBudgetForTests = () => 2;
            TestOverrides.PartitionVerdictWithinAttemptRerunEnabled = true;
            SetPartitionVerdictKeyHooks("timeline-tree", "timeline-main", "timeline-commit");
            var admitted = new ConcurrentQueue<string>();
            TestOverrides.OnInfrastructureShardResourcesAcquiredForTests = admitted.Enqueue;
            var siblingStarted = Signal();
            var cancelled = new ConcurrentQueue<int>();

            async Task<GoalAcceptanceVerifier.CommandResult> Runner(string[] args, string _, CancellationToken token)
            {
                if (!IsInfrastructurePartitionTestCall(args)) return BuildResult(args);
                var rerun = args.Contains("--filter-method");
                var index = rerun ? -1 : LaneIndex(args, laneCount);
                if (!fails)
                {
                    WriteMtpTrx(args, 1, [$"EarlyStop{index}Tests.Executes"]);
                    return new(0, "Passed: 1");
                }

                if (!admitted.TryPeek(out var first))
                    throw new InvalidOperationException("Lane execution began before admission was observed.");
                if (rerun || Lane(index) == first)
                {
                    await Event(siblingStarted.Task, "timeline sibling runner started", token);
                    WriteMtpTrx(args, MtpFailureFixturePath());
                    return new(1, "Fixture test failure.");
                }

                siblingStarted.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelled.Enqueue(index);
                    throw;
                }
                throw new InvalidOperationException("Blocked lane returned without cancellation.");
            }

            await using var fixture = new AcceptanceLaneWaitArtifactFixture();
            var coordinator = Coordinator(fixture);
            var options = capture
                ? new AcceptanceRunExecutionOptions
                {
                    LaneWaitTimelineSink = (waits, timeline) => coordinator.PersistLaneWaits(fixture.Attempt, waits, timeline),
                    FailureTimelineFaultForTests = fault
                }
                : new AcceptanceRunExecutionOptions(LaneWaitSink: waits => coordinator.PersistLaneWaits(fixture.Attempt, waits));
            using var lease = DotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock(TimeSpan.FromSeconds(30));
            var slot = StableSlotIndex(lease.Environment.ArtifactsPath);
            using var cancellation = new CancellationTokenSource();
            var goal = GoalId.New();
            var identity = new AcceptanceAttemptIdentity(fixture.Attempt.AttemptId, goal.Value, root, "timeline-tree",
                "timeline-main", "timeline-commit", fixture.Prefix, slot, Environment.ProcessId, null);
            AcceptanceVerificationResult result;
            await using (var owner = new AcceptanceAttemptExecutionOwner(identity, AcceptanceGateEngineSettings.Load(root),
                cancellation.Token, options))
            {
                var gate = new GoalAcceptanceVerifier(TestOverrides, Runner).RunOwnedAsync(root, goal, null, slot, lease, owner);
                try
                {
                    await Event(gate, "timeline gate completed");
                    result = await gate;
                }
                finally
                {
                    await cancellation.CancelAsync();
                    try { await Event(gate, "timeline gate cleanup"); }
                    catch (OperationCanceledException) { }
                }
            }

            return new(result, ReadAttempt(File.ReadAllText(fixture.Attempt.MetadataPath)), admitted.ToArray(), cancelled.ToArray());
        }
        finally
        {
            ResetPartitionVerdictKeyHooks();
            TestOverrides.OnInfrastructureShardResourcesAcquiredForTests = null;
            DeleteDirectoryWithRetry(root);
        }
    }

    private static double Offset(double? value) => Assert.IsType<double>(value);

    private static AcceptanceCheckResult StopReceipt(AcceptanceVerificationResult result) =>
        Assert.Single(result.Checks!, check => check.Name == AcceptanceLaneEarlyStop.ReceiptName);

    private static (string Name, bool Passed)[] CheckResults(AcceptanceVerificationResult result) =>
        result.Checks!.Select(check => (check.Name, check.Passed)).ToArray();

    private static ConductorParallelAcceptanceAttemptCoordinator Coordinator(AcceptanceLaneWaitArtifactFixture fixture) =>
        new(Path.Combine(fixture.DirectoryPath, "acceptance-gate-attempts"), TrunkBranchName.Default);

    private static ConductorParallelAcceptanceAttempt ReadAttempt(string json) =>
        Assert.IsType<ConductorParallelAcceptanceAttempt>(JsonSerializer.Deserialize<ConductorParallelAcceptanceAttempt>(
            json, AcceptanceLaneWaitArtifactFixture.Json));

    private static void AssertWaits(IReadOnlyList<AcceptanceLaneWaitOccurrence> expected, ConductorParallelAcceptanceAttempt attempt) =>
        Assert.Equal(JsonSerializer.Serialize(expected, AcceptanceLaneWaitArtifactFixture.Json),
            JsonSerializer.Serialize(attempt.LaneWaits, AcceptanceLaneWaitArtifactFixture.Json));

    private sealed record GateRun(AcceptanceVerificationResult Result, ConductorParallelAcceptanceAttempt Attempt,
        string[] Admitted, int[] Cancelled);
}
