using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

// The wake signal, kernel, driver, and diagnostic clock are scoped to the fixture.
public sealed class ConductorWakeSweepStepLedgerTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task WatchWake_SweepLineReportsWakeStepsAndTheirRemainder()
    {
        await Task.Yield();
        var (kernel, _) = SimpleGoal();
        var clock = new ConductorTickPhaseRemainderTests.FixtureClock();
        var cpu = TimeSpan.Zero;
        var wakeSweeps = 0;
        var activePhase = "";
        using var wake = new TestWakeSignal(waitNumber => waitNumber == 1);
        var ticks = new List<BatchTickSummary>();
        var loop = new ConductorBatchLoop(measuredSweep: _ =>
        {
            if (activePhase == "wake-sweep")
            {
                wakeSweeps++;
                ConductorTickStepLedger.Measure("kernel-reload", () =>
                {
                    ConductorTickStepLedger.MeasureKernelReload("wake-reload-child", () => Advance(2));
                    Advance(8);
                });
                ConductorTickStepLedger.Measure("owned-root-reap", () =>
                {
                    ConductorTickStepLedger.Measure("owned-root-build-roots", () => Advance(3));
                    ConductorTickStepLedger.Measure("registered-run-roots", () => Advance(4));
                    Advance(2);
                });
                ConductorTickStepLedger.Measure("wake-only-step", () => Advance(7));
                clock.Advance(4);
            }
            else
            {
                ConductorTickStepLedger.Measure("regular-sweep-step", () => Advance(11));
            }
            return null;
        }, processCpuTime: () => cpu, janitorialPhaseProbe: phase => activePhase = phase,
            janitorialTimestamp: clock.JanitorialTimestamp).WithDiagnosticTimeProvider(clock);

        var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getRunningCount: () => ConductorAutonomyPolicy.Conservative.MaxConcurrentPaidWorkers);
        loop.Run(kernel, driver, ConductorAutonomyPolicy.Conservative, NoStopPath(),
            maxIterations: 2, watchInterval: TimeSpan.FromMinutes(1), wakeSignal: wake, onTick: ticks.Add);

        Assert.Equal(1, wake.SignaledWaits);
        Assert.Equal(1, wakeSweeps);
        Assert.Equal(2, ticks.Count);
        Assert.DoesNotContain(" wake_sweep_", ConductorBatchLoopTestsStepLedger.Phase(ticks[0], "sweep"), StringComparison.Ordinal);
        var sweep = ConductorBatchLoopTestsStepLedger.Phase(ticks[1], "sweep");
        Assert.Contains(" elapsed_ms=11 ", sweep, StringComparison.Ordinal);
        Assert.Contains(" wake_sweep_elapsed_ms=30 ", sweep, StringComparison.Ordinal);
        Assert.Contains(" wake_sweep_steps=kernel-reload:10:1,", sweep, StringComparison.Ordinal);
        Assert.Contains(",wake-only-step:7:1 ", sweep, StringComparison.Ordinal);
        Assert.Contains(" wake_sweep_owned_root_reap_steps=own:2:1,owned-root-build-roots:3:1,", sweep, StringComparison.Ordinal);
        Assert.Contains(",registered-run-roots:4:1 ", sweep, StringComparison.Ordinal);
        Assert.Contains(" wake_sweep_root_wall=kernel-reload:10,owned-root-reap:9,wake-only-step:7,wake-sweep-remainder:4 ",
            sweep, StringComparison.Ordinal);
        Assert.Contains(" sweep_root_wall=regular-sweep-step:11,sweep-remainder:0 ", sweep, StringComparison.Ordinal);
        Assert.Matches(@" kernel_reload_steps=\S*,wake-reload-child:\d+:1,", sweep);

        void Advance(int milliseconds)
        {
            cpu += TimeSpan.FromMilliseconds(milliseconds);
            clock.Advance(milliseconds);
        }
    }
}
