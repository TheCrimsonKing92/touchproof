using Mcg.AgentOrchestrator.App.Orchestration;

[Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class ConductorBatchLoopTestsSlowGoalVisitRecord
{
    private static readonly string CandidateA = new('a', 40);
    private static readonly string CandidateB = new('b', 40);

    [Fact]
    public void SlowHeldVisitEmitsOneRecordWithNamedFields()
    {
        using var visit = new HeldVisit();
        var tick = visit.Run(1250, CandidateA, cpuMilliseconds: 23, outcomeCapacity: (250, 7));

        Assert.Equal(1, tick.Held);
        Assert.Equal(
            $"PHASE_TIMING tick={tick.Tick} phase=slow-goal-visit goal={visit.Label} outcome=Held owner=unavailable visit_ms=1500 " +
            "top_step=walk-goal-overhead top_step_wall_ms=1500 top_step_cpu_ms=30 repeated_input=false unavailable_inputs=none",
            Record(tick));
    }

    [Fact]
    public void RepeatedInputsSetFlagUntilCandidateChanges()
    {
        using var visit = new HeldVisit();
        Assert.EndsWith(" repeated_input=false unavailable_inputs=none", Record(visit.Run(1500, CandidateA)), StringComparison.Ordinal);
        Assert.EndsWith(" repeated_input=true unavailable_inputs=none", Record(visit.Run(1500, CandidateA)), StringComparison.Ordinal);
        Assert.EndsWith(" repeated_input=false unavailable_inputs=none", Record(visit.Run(1500, CandidateB)), StringComparison.Ordinal);
    }

    [Fact]
    public void ShortVisitEmitsNoRecordAndFirstVisitReportsFalse()
    {
        using var visit = new HeldVisit();
        var first = Record(visit.Run(1000, CandidateA));
        Assert.Contains(" visit_ms=1000 ", first, StringComparison.Ordinal);
        Assert.Contains(" top_step_cpu_ms=0 ", first, StringComparison.Ordinal);
        Assert.EndsWith(" repeated_input=false unavailable_inputs=none", first, StringComparison.Ordinal);

        var shortVisit = visit.Run(999, CandidateB);
        Assert.Equal(1, shortVisit.Held);
        Assert.DoesNotContain(shortVisit.ProgressLines!, line => line.Contains(" phase=slow-goal-visit ", StringComparison.Ordinal));
        Assert.EndsWith(" repeated_input=true unavailable_inputs=none", Record(visit.Run(1000, CandidateB)), StringComparison.Ordinal);
    }

    [Fact]
    public void UnavailableInputTokenIsNamedAndClearsFlag()
    {
        using var visit = new HeldVisit();
        Assert.EndsWith(" repeated_input=false unavailable_inputs=none", Record(visit.Run(1500, CandidateA)), StringComparison.Ordinal);
        Assert.EndsWith(" repeated_input=true unavailable_inputs=none", Record(visit.Run(1500, CandidateA)), StringComparison.Ordinal);
        Assert.EndsWith(" repeated_input=false unavailable_inputs=candidate", Record(visit.Run(1500, null)), StringComparison.Ordinal);
        Assert.EndsWith(" repeated_input=false unavailable_inputs=candidate", Record(visit.Run(1500, null)), StringComparison.Ordinal);
        Assert.EndsWith(" repeated_input=false unavailable_inputs=none", Record(visit.Run(1500, CandidateA)), StringComparison.Ordinal);
    }

    private static string Record(BatchTickSummary tick) => ConductorBatchLoopTestsStepLedger.Phase(tick, "slow-goal-visit");

    private sealed class HeldVisit : TimeProvider, IDisposable
    {
        private readonly HeldGoalWorkerFixture _fixture = new(80);
        private readonly ConductorBatchLoop _loop;
        private long _wallTicks;
        private TimeSpan _cpu;
        private TimeSpan _heldWall;
        private TimeSpan _heldCpu;
        private (int WallMilliseconds, int CpuMilliseconds) _outcomeCapacity;
        private string? _candidate;

        internal HeldVisit()
        {
            _fixture.Task.SetDispatchBaseCommit(new string('c', 40));
            _loop = new ConductorBatchLoop(processCpuTime: () => _cpu,
                refreshGoalDispatchesBeforeAdvance: (_, _) => { _fixture.Refresh(); return null; })
                .WithDiagnosticTimeProvider(this).WithStepProbe(ObserveStep);
        }

        internal string Label => _fixture.Goal.Id.Value[..8];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _wallTicks;

        internal BatchTickSummary Run(int wallMilliseconds, string? candidate, int cpuMilliseconds = 0,
            (int WallMilliseconds, int CpuMilliseconds) outcomeCapacity = default)
        {
            _heldWall = TimeSpan.FromMilliseconds(wallMilliseconds);
            _heldCpu = TimeSpan.FromMilliseconds(cpuMilliseconds);
            _outcomeCapacity = outcomeCapacity;
            _candidate = candidate;
            return ConductorBatchLoopTestsStepLedger.OneTick(_loop, _fixture.Kernel, _fixture.Driver);
        }

        private void ObserveStep(string step)
        {
            if (step == "walk-hold-entry-gates")
                ConductorTickStepLedger.ObserveWalkSubstepCandidate(_candidate);
            if (step == "walk-held-goal")
            {
                _wallTicks += _heldWall.Ticks;
                _cpu += _heldCpu;
            }
            if (step == "walk-outcome-capacity")
            {
                _wallTicks += TimeSpan.FromMilliseconds(_outcomeCapacity.WallMilliseconds).Ticks;
                _cpu += TimeSpan.FromMilliseconds(_outcomeCapacity.CpuMilliseconds);
            }
        }

        public void Dispose() => _fixture.Dispose();
    }
}
