using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: fixed instants and an owned attempts directory and outcome store per test.
public sealed class CostGoalCpuOutcomeTests
{
    private const string CpuMetric = "gate-test-cpu-seconds";
    private static readonly DateTimeOffset FiledAt = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AdoptedAt = FiledAt.AddDays(1);

    [Theory]
    [InlineData("70%", true)]
    [InlineData("80%", false)]
    public void ClassScopedCpuDecrease_UsesInclusiveTarget(string target, bool meetsTarget)
    {
        using var fixture = new AttemptFixture();
        var line = new OutcomeMetricLine(CpuMetric, "decrease", target, 3, Class: "C");
        var before = Enumerable.Range(1, 3).Select(day =>
            fixture.GateWithLanes(FiledAt.AddDays(-day), 600_000, 400_000, 50_000)).ToArray();
        var after = Enumerable.Range(1, 3).Select(day =>
            fixture.GateWithLanes(AdoptedAt.AddDays(day), 180_000, 120_000, 900_000)).ToArray();

        var record = fixture.RecordFiling(line, before);
        Assert.Equal(new OutcomeMetricBaseline(line, 1000, 3, null), Assert.Single(record.Filing.Baselines));

        var result = Evaluate(record, after, AdoptedAt.AddDays(3));
        Assert.Equal(meetsTarget ? CostGoalOutcomeState.Met : CostGoalOutcomeState.Missed, result.State);
        Assert.Equal(1000d, result.Before);
        Assert.Equal(300d, result.After);
        Assert.Equal(3, result.AfterSampleSize);
        Assert.Null(result.Reason);
    }

    [Fact]
    public void WholeGateCpu_SumsAllClassesAcrossLanesOfEachObservedAttempt()
    {
        using var fixture = new AttemptFixture();
        var line = new OutcomeMetricLine(CpuMetric, "decrease", "70%", 3);
        var before = new[]
        {
            fixture.GateWithLanes(FiledAt.AddDays(-3), 600_000, 400_000, 10_000),
            fixture.GateWithLanes(FiledAt.AddDays(-2), 600_000, 400_000, 50_000),
            fixture.GateWithLanes(FiledAt.AddDays(-1), 600_000, 400_000, 90_000)
        };
        var after = new[]
        {
            fixture.GateWithLanes(AdoptedAt.AddDays(1), 180_000, 120_000, 10_000),
            fixture.GateWithLanes(AdoptedAt.AddDays(2), 180_000, 120_000, 200_000),
            fixture.GateWithLanes(AdoptedAt.AddDays(3), 180_000, 120_000, 900_000)
        };
        fixture.GateWithLanes(AdoptedAt.AddDays(3), 9_999_000, 9_999_000, 0);

        var record = fixture.RecordFiling(line, before);
        Assert.Equal(new OutcomeMetricBaseline(line, 1050, 3, null), Assert.Single(record.Filing.Baselines));

        var result = Evaluate(record, after, AdoptedAt.AddDays(3));
        Assert.Equal(1050d, result.Before);
        Assert.Equal(500d, result.After);
        Assert.Equal(CostGoalOutcomeState.Missed, result.State);
    }

    [Fact]
    public void MissingSummaries_LeaveWindowsUnfilledWhileAnAbsentClassContributesZero()
    {
        using var fixture = new AttemptFixture();
        var line = new OutcomeMetricLine(CpuMetric, "decrease", "70%", 3, Class: "C");
        var before = Enumerable.Range(1, 3).Select(day =>
            fixture.GateWithLanes(FiledAt.AddDays(-day), 600_000, 400_000, 50_000)).ToArray();
        var record = fixture.RecordFiling(line, before);
        var otherClass = fixture.Gate(AdoptedAt.AddDays(2));
        AttemptFixture.WriteLane(otherClass, "unit", AttemptFixture.ClassRecord("c", 500_000));
        var after = new[]
        {
            fixture.GateWithLanes(AdoptedAt.AddDays(1), 180_000, 120_000, 50_000),
            otherClass,
            fixture.Gate(AdoptedAt.AddDays(3))
        };

        Assert.Equal(0d, CostGoalOutcomeMetric.Sample(CpuMetric, otherClass, line.Class));
        var pending = Evaluate(record, after, AdoptedAt.AddDays(3));
        Assert.Equal(CostGoalOutcomeState.Pending, pending.State);
        Assert.Null(pending.After);
        Assert.Equal(2, pending.AfterSampleSize);

        var expired = Evaluate(record, after, AdoptedAt.AddDays(7));
        Assert.Equal(CostGoalOutcomeState.InsufficientData, expired.State);
        Assert.Equal("window-unfilled", expired.Reason);
        Assert.Null(expired.After);
        Assert.Equal(2, expired.AfterSampleSize);
    }

    [Fact]
    public void Parser_AcceptsClassOnGateTestCpuSeconds()
    {
        var parsed = CostGoalOutcomeMetric.Parse(
            "## Outcome metric\nmetric: gate-test-cpu-seconds; direction: decrease; target: 70%; window: 3 gates; class:  C  ");

        Assert.Empty(parsed.Defects);
        Assert.Equal(new OutcomeMetricLine(CpuMetric, "decrease", "70%", 3, Class: "C"), Assert.Single(parsed.Metrics));
    }

    [Theory]
    [InlineData("selection-milliseconds", "C", "does not accept class")]
    [InlineData("executed-class-count", "C", "does not accept class")]
    [InlineData("full-gate-rate", "C", "does not accept class")]
    [InlineData(CpuMetric, "C D", "requires a nonempty class name without whitespace")]
    public void Parser_RejectsInvalidClassDeclarations(string metric, string className, string reason)
    {
        var parsed = CostGoalOutcomeMetric.Parse(
            $"## Outcome metric\nmetric: {metric}; direction: decrease; target: 70%; window: 3 gates; class: {className}");

        Assert.Empty(parsed.Metrics);
        Assert.Equal($"metric '{metric}' {reason}", Assert.Single(parsed.Defects));
    }

    private static CostGoalOutcomeResult Evaluate(CostGoalOutcomeRecord record,
        IEnumerable<OutcomeGateObservation> gates, DateTimeOffset evaluatedAt) =>
        Assert.Single(CostGoalOutcomeVerdict.Evaluate(record, gates, "landed", (_, _) => false, AdoptedAt, evaluatedAt));

    private sealed class AttemptFixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("cpu-outcome-").FullName;
        private int serial;

        internal OutcomeGateObservation Gate(DateTimeOffset time)
        {
            var attempt = FormattableString.Invariant($"attempt-0-{time:yyyyMMddHHmmssfff}-{++serial:x32}");
            var directory = Directory.CreateDirectory(Path.Combine(root, "acceptance-gate-attempts", "g"));
            return CostGoalOutcomeBaselineTests.Gate(Path.Combine(directory.FullName, attempt), time, 1);
        }

        internal OutcomeGateObservation GateWithLanes(DateTimeOffset time, int unit, int integration, int other)
        {
            var gate = Gate(time);
            WriteLane(gate, "unit", ClassRecord("C", unit), ClassRecord("c", other));
            WriteLane(gate, "integration-run-1", ClassRecord("C", integration));
            return gate;
        }

        internal static void WriteLane(OutcomeGateObservation gate, string lane, params string[] records) =>
            File.WriteAllLines($"{gate.Id}.{lane}.launch-lock-summary.txt", records);

        internal static string ClassRecord(string name, int milliseconds) => FormattableString.Invariant(
            $"LAUNCH_LOCK_CPU_BY_CLASS pid=1 class={name} child_cpu_ms={milliseconds:F3} inproc_cpu_ms_apportioned=10000.000 child_kernel_ms=1000.000");

        internal CostGoalOutcomeRecord RecordFiling(OutcomeMetricLine line, IEnumerable<OutcomeGateObservation> before)
        {
            var store = new CostGoalOutcomeStore(root);
            var goal = GoalId.New();
            store.RecordFiling(goal, new(FiledAt, null, CostGoalOutcomeMetric.BaselinesAt([line], before, FiledAt)));
            var record = store.Read(goal);
            Assert.NotNull(record);
            return record;
        }

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(root);
    }
}
