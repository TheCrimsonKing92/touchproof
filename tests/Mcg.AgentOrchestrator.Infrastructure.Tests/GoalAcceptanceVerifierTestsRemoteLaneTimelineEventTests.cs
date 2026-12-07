using System.Collections.Concurrent;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection(TestCollections.GoalAcceptanceVerifier)]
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
            var events = structured.Where(progress => progress.CurrentTarget == RemoteLaneTakeoverGateFixture.Lane && progress.Phase == phase);
            var output = lines.Where(entry => entry.StartsWith("PHASE_PROGRESS ") &&
                entry.Contains($"phase={phase} ") && entry.Contains($"target=\"{RemoteLaneTakeoverGateFixture.Lane}\""));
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
}
