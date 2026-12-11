using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;

// Each fixture owns its kernel, driver, clock and tick ledger.
public sealed class ConductorTickPhaseRemainderTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact]
    public void PhaseLines_SubtractRootWallTimeOnce()
    {
        var (kernel, _) = SimpleGoal();
        var clock = new FixtureClock();
        var driver = MakeDriver();
        var createMemo = driver.TestImpactPlanMemoFactory;
        driver.TestImpactPlanMemoFactory = () =>
        {
            RecordMeasuredSteps(clock);
            clock.Advance(40);
            return createMemo();
        };

        var loop = new ConductorBatchLoop(measuredSweep: _ =>
        {
            RecordMeasuredSteps(clock);
            return null;
        }, janitorialPhaseProbe: phase =>
        {
            if (phase == "policy-decision-checkpoint-persist")
                clock.Advance(40);
            if (phase == "retire-until-goal-lessons")
            {
                RecordMeasuredSteps(clock);
                clock.Advance(40);
            }
        }, janitorialTimestamp: clock.JanitorialTimestamp).WithDiagnosticTimeProvider(clock);

        var tick = ConductorBatchLoopTestsStepLedger.OneTick(loop, kernel, driver);
        var sweep = ConductorBatchLoopTestsStepLedger.Phase(tick, "sweep");
        AssertRemainder(sweep, "sweep");
        Assert.Contains(" sweep_remainder_ms=40 ", sweep, StringComparison.Ordinal);
        Assert.Contains(" terminal_sweep_ms=60 ", sweep, StringComparison.Ordinal);
        Assert.Contains(" readmit_setaside_ms=40 ", sweep, StringComparison.Ordinal);
        Assert.Contains(" policy_decision_checkpoint_persist_ms=40 ", sweep, StringComparison.Ordinal);
        Assert.Contains(" sweep-phase-remainder=0 ", sweep, StringComparison.Ordinal);
        AssertRemainder(ConductorBatchLoopTestsStepLedger.Phase(tick, "prewalk"), "prewalk");
        AssertRemainder(ConductorBatchLoopTestsStepLedger.Phase(tick, "acceptance-admission"), "admission");
    }

    private static void RecordMeasuredSteps(FixtureClock clock)
    {
        // Record out of order and use the first name again as a child of the third.
        ConductorTickStepLedger.Measure("fixture-b", () => clock.Advance(20));
        ConductorTickStepLedger.Measure("fixture-a", () => clock.Advance(10));
        ConductorTickStepLedger.Measure("fixture-c", () =>
        {
            ConductorTickStepLedger.Measure("fixture-a", () => clock.Advance(3));
            ConductorTickStepLedger.Measure("fixture-child", () => clock.Advance(2));
            clock.Advance(25);
        });
    }

    private static void AssertRemainder(string line, string phase)
    {
        Assert.Contains(" elapsed_ms=100 ", line, StringComparison.Ordinal);
        var rootWall = Assert.Single(line.Split(' '), token => token.StartsWith($"{phase}_root_wall=", StringComparison.Ordinal));
        Assert.Contains("fixture-a:10,fixture-b:20,fixture-c:30", rootWall, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-child:", rootWall, StringComparison.Ordinal);
        Assert.EndsWith($",{phase}-remainder:40", rootWall, StringComparison.Ordinal);
        var steps = Assert.Single(line.Split(' '), token => token.StartsWith($"{phase}_steps=", StringComparison.Ordinal));
        Assert.Contains("fixture-child:", steps, StringComparison.Ordinal);
    }

    internal sealed class FixtureClock : TimeProvider
    {
        private long _milliseconds;

        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => _milliseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(_milliseconds);
        public long JanitorialTimestamp() => _milliseconds * Stopwatch.Frequency / TimestampFrequency;
        internal void Advance(int milliseconds) => _milliseconds += milliseconds;
    }
}
