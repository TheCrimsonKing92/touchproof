using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Infrastructure;
using Scenario = GoalAcceptanceVerifierDotnetBuildSlotTestsRemoteLaneExecution.Scenario;

internal static class RemoteLaneTakeoverGateFixture
{
    internal const string Lane = "infrastructure tests: Lane 0";

    internal static Scenario Create(out TakeoverClock clock)
    {
        var scenario = new GoalAcceptanceVerifierDotnetBuildSlotTestsRemoteLaneExecution().CreateScenario();
        scenario.Configure([0], leaseSeconds: 3600);
        var path = Path.Combine(scenario.Root, "config", "acceptance-manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        manifest["checks"]![0]!["timeoutMinutes"] = 40;
        var lanes = manifest["engine"]!["infrastructureTestLanes"]!.AsArray();
        for (var index = 0; index < lanes.Count; index++)
            lanes[index]!["estimatedSerialSeconds"] = index == 0 ? 400 : 1000;
        File.WriteAllText(path, manifest.ToJsonString());
        File.WriteAllText(scenario.Overrides.RemoteLaneOfferHistoryPathForTests!, "");
        clock = new();
        scenario.Overrides.RemoteLaneTimeProviderForTests = clock;
        return scenario;
    }

    internal sealed class TakeoverClock : TimeProvider
    {
        private long _ticks;
        internal TimeProvider DeadlineTimer { get; set; } = TimeProvider.System;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            DeadlineTimer.CreateTimer(callback, state, dueTime, period);
        internal void Advance(int seconds) => Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }

    internal static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static async Task Event(Task task, string name)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { throw new TimeoutException("Missing event: " + name); }
    }

    internal static async Task<AcceptanceVerificationResult> Gate(Task<AcceptanceVerificationResult> task)
    {
        await Event(task, "gate verdict");
        return await task;
    }

    internal static async Task Drain(Task task)
    {
        try { await Event(task, "gate cleanup"); }
        catch (OperationCanceledException) { }
    }
}
