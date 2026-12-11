using Mcg.AgentOrchestrator.App.Orchestration;

// The fake clock and CPU counter are scoped to each fixture.
public sealed class ConductorTickStepLedgerUnknownStepTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SweepLine_ReportsAnUnlistedStepOnlyWhenMeasured(bool measureStep)
    {
        var (kernel, _) = SimpleGoal();
        var clock = new ConductorTickPhaseRemainderTests.FixtureClock();
        var cpu = TimeSpan.Zero;
        const string name = "zz-unlisted-step";
        var loop = new ConductorBatchLoop(measuredSweep: _ =>
        {
            if (measureStep)
                ConductorTickStepLedger.Measure(name, Advance);
            else
                Advance();
            return null;
        }, processCpuTime: () => cpu, janitorialTimestamp: clock.JanitorialTimestamp).WithDiagnosticTimeProvider(clock);

        var tick = ConductorBatchLoopTestsStepLedger.OneTick(loop, kernel, MakeDriver());
        var sweep = ConductorBatchLoopTestsStepLedger.Phase(tick, "sweep");
        Assert.Contains(" elapsed_ms=7 ", sweep, StringComparison.Ordinal);
        if (measureStep)
        {
            Assert.Contains($",{name}:7:1 ", sweep, StringComparison.Ordinal);
            Assert.Contains($" sweep_root_wall={name}:7,sweep-remainder:0 ", sweep, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain(name, sweep, StringComparison.Ordinal);
            Assert.Contains(" sweep_root_wall=sweep-remainder:7 ", sweep, StringComparison.Ordinal);
        }

        void Advance()
        {
            cpu += TimeSpan.FromMilliseconds(7);
            clock.Advance(7);
        }
    }
}
