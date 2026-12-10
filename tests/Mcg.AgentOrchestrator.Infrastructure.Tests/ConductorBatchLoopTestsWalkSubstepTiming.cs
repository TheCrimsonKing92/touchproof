using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

[Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class ConductorBatchLoopTestsWalkSubstepTiming(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact]
    public void WalkReportsSubstepTotalsAndHotGoalRevisions()
    {
        var (kernel, first) = SimpleGoal();
        var second = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Second walk goal");
        var firstRevision = new string('a', 40);
        var secondRevision = new string('b', 40);
        var clock = new FixtureClock();
        var cpu = TimeSpan.Zero;
        var driver = MakeDriver(createWorkspace: goal =>
        {
            var isFirst = goal.Id == first.Id;
            ConductorTickStepLedger.ObserveWalkSubstepCandidate(isFirst ? firstRevision : secondRevision);
            clock.Advance(isFirst ? 7 : 13);
            cpu += TimeSpan.FromMilliseconds(isFirst ? 4 : 8);
            return "/tmp/workspace";
        });
        var loop = new ConductorBatchLoop(processCpuTime: () => cpu).WithDiagnosticTimeProvider(clock);

        var tick = ConductorBatchLoopTestsStepLedger.OneTick(loop, kernel, driver);
        var line = ConductorBatchLoopTestsStepLedger.Phase(tick, "per-goal-walk");

        Assert.Equal(2, tick.Advanced);
        Assert.Contains(" walk_substeps=hold-create-workspace:20:12:2 ", line, StringComparison.Ordinal);
        Assert.Contains($" walk_substep_hot={second.Id.Value[..8]}@bbbbbbbb/hold-create-workspace:13:8:1," +
            $"{first.Id.Value[..8]}@aaaaaaaa/hold-create-workspace:7:4:1 ", line, StringComparison.Ordinal);
        Assert.Contains("walk-hold-entry-gates:12:20:2", line, StringComparison.Ordinal);
        Assert.EndsWith(" cpu_ms=12", line, StringComparison.Ordinal);
    }

    private sealed class FixtureClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(long milliseconds) => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
    }
}
