using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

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
            "top_step=walk-held-goal top_step_wall_ms=1250 top_step_cpu_ms=23 steps=walk-held-goal:1250:23,walk-outcome-capacity:250:7 repeated_input=false unavailable_inputs=none",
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

    [Fact]
    public void NestedStepRanksAboveOverheadBySelfTime()
    {
        using var visit = new HeldVisit();
        var tick = visit.Run(CandidateA, new Dictionary<string, (int, int)>
        {
            ["walk-held-goal"] = (1250, 23),
            ["walk-goal-overhead"] = (200, 5),
        });

        Assert.Contains(" visit_ms=1450 top_step=walk-held-goal top_step_wall_ms=1250 top_step_cpu_ms=23 " +
            "steps=walk-held-goal:1250:23,walk-goal-overhead:200:5 ", Record(tick), StringComparison.Ordinal);
    }

    [Fact]
    public void OverheadRanksFirstWhenItsSelfTimeIsLargest()
    {
        using var visit = new HeldVisit();
        var tick = visit.Run(CandidateA, new Dictionary<string, (int, int)>
        {
            ["walk-held-goal"] = (250, 7),
            ["walk-goal-overhead"] = (1250, 23),
        });

        Assert.Contains(" visit_ms=1500 top_step=walk-goal-overhead top_step_wall_ms=1250 top_step_cpu_ms=23 " +
            "steps=walk-goal-overhead:1250:23,walk-held-goal:250:7 ", Record(tick), StringComparison.Ordinal);
    }

    [Fact]
    public void StepsListsOnlyTheThreeLargestSelfWallTimes()
    {
        using var visit = new HeldVisit();
        var tick = visit.Run(CandidateA, new Dictionary<string, (int, int)>
        {
            ["walk-running-refresh"] = (300, 6),
            ["walk-hold-entry-gates"] = (200, 12),
            ["walk-held-goal"] = (400, 4),
            ["walk-outcome-capacity"] = (100, 18),
        });

        Assert.Contains(" visit_ms=1000 top_step=walk-held-goal top_step_wall_ms=400 top_step_cpu_ms=4 " +
            "steps=walk-held-goal:400:4,walk-running-refresh:300:6,walk-hold-entry-gates:200:12 ", Record(tick), StringComparison.Ordinal);
    }

    [Fact]
    public void ConsecutiveGoalsInOneTickReportIndependentDeltas()
    {
        using var visit = new HeldVisit();
        using var secondWorker = new HeldGoalWorkerFixture(80);
        var secondLabel = visit.AddRunningGoal(secondWorker);
        var tick = visit.Run(CandidateA,
            new Dictionary<string, (int, int)>
            {
                ["walk-held-goal"] = (1200, 18),
                ["walk-running-refresh"] = (100, 5),
            },
            new Dictionary<string, (int, int)>
            {
                ["walk-held-goal"] = (100, 2),
                ["walk-outcome-capacity"] = (1100, 9),
            });

        Assert.Equal(2, tick.Held);
        var records = tick.ProgressLines!.Where(line => line.StartsWith(
            $"PHASE_TIMING tick={tick.Tick} phase=slow-goal-visit ", StringComparison.Ordinal)).ToArray();
        Assert.Single(records, line => line.Contains($" goal={visit.Label} ", StringComparison.Ordinal));
        Assert.Single(records, line => line.Contains($" goal={secondLabel} ", StringComparison.Ordinal));
        Assert.Collection(records,
            first => Assert.Contains(" visit_ms=1300 top_step=walk-held-goal top_step_wall_ms=1200 top_step_cpu_ms=18 " +
                "steps=walk-held-goal:1200:18,walk-running-refresh:100:5 ", first, StringComparison.Ordinal),
            second => Assert.Contains(" visit_ms=1200 top_step=walk-outcome-capacity top_step_wall_ms=1100 top_step_cpu_ms=9 " +
                "steps=walk-outcome-capacity:1100:9,walk-held-goal:100:2 ", second, StringComparison.Ordinal));
    }

    private static string Record(BatchTickSummary tick) => ConductorBatchLoopTestsStepLedger.Phase(tick, "slow-goal-visit");

    private sealed class HeldVisit : TimeProvider, IDisposable
    {
        private readonly HeldGoalWorkerFixture _fixture = new(80);
        private readonly ConductorBatchLoop _loop;
        private long _wallTicks;
        private TimeSpan _cpu;
        private Dictionary<string, (int WallMilliseconds, int CpuMilliseconds)>[] _timings = [];
        private int _visitIndex;
        private (int WallMilliseconds, int CpuMilliseconds) _afterScopeClose;
        private string? _candidate;

        internal HeldVisit()
        {
            _fixture.Task.SetDispatchBaseCommit(new string('c', 40));
            _loop = new ConductorBatchLoop(processCpuTime: () => _cpu,
                refreshGoalDispatchesBeforeAdvance: (kernel, goal) =>
                {
                    var task = goal.Tasks.Single();
                    var outcome = _fixture.Runner.ReconcileLatestProcess(kernel, goal.Id, task.Id);
                    _fixture.Runner.ApplyRefreshOutcomeAndWriteDiagnostics(kernel, goal.Id, task.Id, outcome);
                    return null;
                })
                .WithDiagnosticTimeProvider(this).WithStepProbe(ObserveStep);
        }

        internal string Label => _fixture.Goal.Id.Value[..8];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            var timestamp = _wallTicks;
            // A closing scope reads CPU and then wall time. Apply the deferred cost after
            // both of its samples so the enclosing visit scope receives the cost.
            Advance(_afterScopeClose);
            _afterScopeClose = default;
            return timestamp;
        }

        internal string AddRunningGoal(HeldGoalWorkerFixture worker)
        {
            var kernel = _fixture.Kernel;
            var goal = kernel.CreateGoal("Second running worker", [new TaskSpec(TaskId.New(), "Review", AgentRole.Reviewer)]);
            kernel.ActivateGoal(goal.Id, [new AgentDefinition(new AgentId("second-reviewer"), "Second reviewer", AgentRole.Reviewer,
                new ModelProfile("Test", "fixture", ModelCapability.Text, SubscriptionMode.ApiKey))]);
            var task = goal.Tasks.Single();
            var process = worker.Process with { ProcessId = worker.Process.ProcessId - 1 };
            kernel.RecordTaskDispatch(goal.Id, task.Id,
                new TaskDispatchRecord("codex-cli", process.Command, process.WorkingDirectory, process.StartedAt));
            kernel.RecordTaskProcessStarted(goal.Id, task.Id, process);
            task.SetDispatchBaseCommit(new string('c', 40));
            return goal.Id.Value[..8];
        }

        internal BatchTickSummary Run(int wallMilliseconds, string? candidate, int cpuMilliseconds = 0,
            (int WallMilliseconds, int CpuMilliseconds) outcomeCapacity = default) =>
            Run(candidate, new Dictionary<string, (int, int)>
            {
                ["walk-held-goal"] = (wallMilliseconds, cpuMilliseconds),
                ["walk-outcome-capacity"] = outcomeCapacity,
            });

        internal BatchTickSummary Run(string? candidate, params Dictionary<string, (int WallMilliseconds, int CpuMilliseconds)>[] timings)
        {
            _timings = timings;
            _visitIndex = -1;
            _candidate = candidate;
            return ConductorBatchLoopTestsStepLedger.OneTick(_loop, _fixture.Kernel, _fixture.Driver);
        }

        private void ObserveStep(string step)
        {
            if (step == "walk-running-refresh")
                _visitIndex++;
            if (step == "walk-hold-entry-gates")
                ConductorTickStepLedger.ObserveWalkSubstepCandidate(_candidate);
            if (_visitIndex < 0) return;

            var timings = _timings[_visitIndex];
            Advance(timings.GetValueOrDefault(step));
            if (step == "walk-outcome-capacity")
                _afterScopeClose = timings.GetValueOrDefault("walk-goal-overhead");
        }

        private void Advance((int WallMilliseconds, int CpuMilliseconds) timing)
        {
            _wallTicks += TimeSpan.FromMilliseconds(timing.WallMilliseconds).Ticks;
            _cpu += TimeSpan.FromMilliseconds(timing.CpuMilliseconds);
        }

        public void Dispose() => _fixture.Dispose();
    }
}
