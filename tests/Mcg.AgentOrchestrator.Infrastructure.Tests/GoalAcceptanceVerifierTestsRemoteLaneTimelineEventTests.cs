using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Infrastructure;
using static RemoteLaneTakeoverGateFixture;

[Xunit.Collection(TestCollections.GoalAcceptanceVerifier)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class GoalAcceptanceVerifierTestsRemoteLaneTimelineEventTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GateOutput_RecordsRemoteLifecycleAndDecidingExecution(bool confirmRemoteStart)
    {
        var structured = new ConcurrentQueue<AcceptanceGateProgress>();
        var lines = new ConcurrentQueue<string>();
        await GoalAcceptanceVerifierTestsRemoteLaneTakeoverArbitrationTests.CompleteWithLateRemoteAsync(
            structured.Enqueue, lines.Enqueue, confirmRemoteStart);

        foreach (var phase in new[] { "remote-lane-offer", "remote-shard-started", "remote-lane-complete",
                     "remote-lane-deadline", "remote-lane-takeover", "remote-lane-cancelled", "remote-lane-discard", "remote-lane-decided" })
        {
            var events = LaneEvents(structured, phase);
            var output = LaneProgressLines(lines, phase);
            if (phase == "remote-shard-started" && !confirmRemoteStart)
            {
                Assert.Empty(events);
                Assert.Empty(output);
                continue;
            }

            var item = Assert.Single(events);
            var line = Assert.Single(output);
            Assert.Equal(TimeSpan.Zero, item.LastObservedAt.Offset);
            Assert.EndsWith($"ts={item.LastObservedAt:O}", line);
            if (phase == "remote-shard-started")
            {
                Assert.Equal(new DateTimeOffset(2026, 10, 6, 0, 0, 50, TimeSpan.Zero), item.LastObservedAt);
                Assert.Contains("execution=remote", line);
            }
            if (phase == "remote-lane-decided") Assert.Contains("execution=local winner=local", line);
            if (phase == "remote-lane-discard") Assert.Contains("execution=remote winner=local", line);
            if (phase == "remote-lane-deadline") Assert.Contains("deadline_at=2026-10-06T00:13:20.0000000+00:00", line);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateSubmissionAfterLaneDecision_LogsCancelAndDiscardWithoutRemoteStart(bool submissionBeforeDiscardCheck)
    {
        var structured = new ConcurrentQueue<AcceptanceGateProgress>();
        var lines = new ConcurrentQueue<string>();
        await GoalAcceptanceVerifierTestsRemoteLaneTakeoverArbitrationTests.CompleteWithLateRemoteAsync(
            structured.Enqueue, lines.Enqueue, submissionBeforeDiscardCheck: submissionBeforeDiscardCheck);

        Assert.Empty(LaneEvents(structured, "remote-shard-started"));
        Assert.Empty(LaneProgressLines(lines, "remote-shard-started"));
        foreach (var phase in new[] { "remote-lane-cancelled", "remote-lane-discard" })
        {
            Assert.Single(LaneEvents(structured, phase));
            Assert.Single(LaneProgressLines(lines, phase));
        }
    }

    private static IEnumerable<AcceptanceGateProgress> LaneEvents(IEnumerable<AcceptanceGateProgress> events, string phase) =>
        events.Where(progress => progress.CurrentTarget == Lane && progress.Phase == phase);

    private static IEnumerable<string> LaneProgressLines(IEnumerable<string> lines, string phase) =>
        lines.Where(entry => entry.StartsWith("PHASE_PROGRESS ") &&
            entry.Contains($"phase={phase} ") && entry.Contains($"target=\"{Lane}\""));

    [Fact]
    public async Task DeadlineWake_DoesNotRepeatPendingLaneClaimOrLogAnOffer()
    {
        const string pendingLane = "infrastructure tests: Lane 1";
        using var scenario = Create(out var clock);
        var deadlineTimer = new ManualStewardTimeProvider();
        clock.DeadlineTimer = deadlineTimer;
        scenario.Overrides.RemoteLaneEarlyOfferDisabledForTests = true;
        scenario.Overrides.ResolveShardCoreBudgetForTests = () => 2;
        File.WriteAllText(scenario.ConfigurationPath, """
            {
              "executors": [{ "id": "fixture-executor", "leaseSeconds": 3600, "slots": 2, "costBudget": 3 }],
              "lanes": ["infrastructure tests: Lane 0", "infrastructure tests: Lane 1"],
              "machineLocalResourceKeys": ["fixture-local"]
            }
            """);
        var manifestPath = Path.Combine(scenario.Root, "config", "acceptance-manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!;
        var lanes = manifest["engine"]!["infrastructureTestLanes"]!.AsArray();
        lanes[1]!["exclusiveResourceKeys"] = new JsonArray("fixture-local");
        lanes[1]!["estimatedSerialSeconds"] = 300;
        lanes[2]!["exclusiveResourceKeys"] = new JsonArray("fixture-local");
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        var handle = new FakeRemoteLaneExecutor.Handle(clock.GetUtcNow());
        var executor = new FakeRemoteLaneExecutor
        {
            Submit = (_, _) => Task.FromResult(new RemoteLaneSubmission(handle))
        };
        scenario.Overrides.RemoteLaneExecutorForTests = executor;
        var holderStarted = Signal();
        var takeoverStarted = Signal();
        var pendingStarted = Signal();
        var releaseHolder = Signal();
        var releaseTakeover = Signal();
        scenario.BeforeLocal = async (index, token) =>
        {
            switch (index)
            {
                case 2:
                    holderStarted.TrySetResult();
                    await releaseHolder.Task.WaitAsync(token);
                    break;
                case 0:
                    takeoverStarted.TrySetResult();
                    await releaseTakeover.Task.WaitAsync(token);
                    break;
                case 1:
                    pendingStarted.TrySetResult();
                    break;
            }
        };

        using var stop = new CancellationTokenSource();
        var gate = scenario.RunAsync(stop.Token);
        try
        {
            await Event(holderStarted.Task, "local resource holder started");
            await Event(handle.Polled.Task, "remote assignment polled");
            await Event(deadlineTimer.TimerCreated.Task, "scheduler deadline timer registered");
            clock.Advance(800);
            deadlineTimer.Advance(TimeSpan.FromMilliseconds(1));
            await Event(takeoverStarted.Task, "deadline wake started a local takeover");
            releaseHolder.TrySetResult();
            await Event(pendingStarted.Task, "queued lane started after the holder completed");
            releaseTakeover.TrySetResult();

            var result = await Gate(gate);
            Assert.True(result.Passed);
            Assert.Equal(Lane, Assert.Single(executor.Requests).Lane);
            var claims = result.LaneWaits!.Where(wait => wait.Lane == pendingLane && wait.Route == "remote");
            // Each admission pass tries once: initially, and again after the holder finishes.
            Assert.Equal(2, claims.Count());
            Assert.DoesNotContain(scenario.Progress, line =>
                line.Contains("phase=remote-lane-offer ") && line.Contains($"target=\"{pendingLane}\""));
        }
        finally { await stop.CancelAsync(); await Drain(gate); }
    }
}
