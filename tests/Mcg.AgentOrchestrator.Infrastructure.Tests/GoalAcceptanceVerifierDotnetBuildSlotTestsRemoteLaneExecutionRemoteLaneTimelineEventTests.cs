using System.Collections.Concurrent;
using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection(TestCollections.JobAccounting)]
public sealed class GoalAcceptanceVerifierDotnetBuildSlotTestsRemoteLaneExecutionRemoteLaneTimelineEventTests
{
    [Fact]
    public async Task GateOutput_RecordsRemoteLifecycleAndDecidingExecution()
    {
        var structured = new ConcurrentQueue<AcceptanceGateProgress>();
        using var log = new StringWriter(CultureInfo.InvariantCulture);
        var original = Console.Out;
        try
        {
            Console.SetOut(TextWriter.Synchronized(log));
            await GoalAcceptanceVerifierDotnetBuildSlotTestsRemoteLaneExecutionRemoteLaneTakeoverArbitrationTests.CompleteWithLateRemoteAsync(structured.Enqueue);
        }
        finally { Console.SetOut(original); }

        var lines = log.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        foreach (var phase in new[] { "remote-lane-offer", "remote-shard-started", "remote-lane-complete",
                     "remote-lane-deadline", "remote-lane-takeover", "remote-lane-cancelled", "remote-lane-discard", "remote-lane-decided" })
        {
            var item = Assert.Single(structured, progress => progress.CurrentTarget == RemoteLaneTakeoverGateFixture.Lane && progress.Phase == phase);
            var line = Assert.Single(lines, entry => entry.StartsWith("PHASE_PROGRESS ") &&
                entry.Contains($"phase={phase} ") && entry.Contains($"target=\"{RemoteLaneTakeoverGateFixture.Lane}\""));
            Assert.Equal(TimeSpan.Zero, item.LastObservedAt.Offset);
            Assert.EndsWith($"ts={item.LastObservedAt:O}", line);
            if (phase == "remote-lane-decided") Assert.Contains("execution=local winner=local", line);
            if (phase == "remote-lane-discard") Assert.Contains("execution=remote winner=local", line);
            if (phase == "remote-lane-deadline") Assert.Contains("deadline_at=2026-10-06T00:13:20.0000000+00:00", line);
        }
    }
}
