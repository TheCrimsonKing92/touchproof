using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: fixed instants and an owned attempts directory and outcome store per test.
public sealed class CostGoalLaunchOutcomeTests
{
    private static readonly DateTimeOffset FiledAt = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AdoptedAt = FiledAt.AddDays(1);

    [Theory]
    [InlineData("70%", true)]
    [InlineData("80%", false)]
    public void ClassScopedLaunchDecrease_UsesInclusiveTarget(string target, bool meetsTarget)
    {
        using var fixture = new AttemptFixture();
        var line = ParseLaunches(target, "; class: C");
        var before = Enumerable.Range(1, 3).Select(day =>
            fixture.GateWithLanes(FiledAt.AddDays(-day), 600, 400)).ToArray();
        var after = Enumerable.Range(1, 3).Select(day =>
            fixture.GateWithLanes(AdoptedAt.AddDays(day), 180, 120)).ToArray();

        var record = fixture.RecordFiling([line], before);
        var baseline = Assert.Single(record.Filing.Baselines);
        Assert.Equal(new OutcomeMetricBaseline(line, 1000, 3, null), baseline);
        Assert.Equal("C", baseline.Line.Class);

        var result = Assert.Single(Evaluate(record, after, AdoptedAt.AddDays(3)));
        Assert.Equal(meetsTarget ? CostGoalOutcomeState.Met : CostGoalOutcomeState.Missed, result.State);
        Assert.Equal(1000d, result.Before);
        Assert.Equal(300d, result.After);
        Assert.Equal(3, result.AfterSampleSize);
        Assert.Null(result.Reason);
    }

    [Fact]
    public void WholeGateAndStoredClassScope_UseTheirOwnMedian()
    {
        using var fixture = new AttemptFixture();
        var whole = ParseLaunches("70%");
        var scoped = ParseLaunches("70%", "; class: C");
        var before = new[]
        {
            fixture.GateWithLanes(FiledAt.AddDays(-3), 600, 400, 20),
            fixture.GateWithLanes(FiledAt.AddDays(-2), 600, 400, 50),
            fixture.GateWithLanes(FiledAt.AddDays(-1), 600, 400, 500)
        };
        var after = new[]
        {
            fixture.GateWithLanes(AdoptedAt.AddDays(1), 180, 120, 100),
            fixture.GateWithLanes(AdoptedAt.AddDays(2), 180, 120, 200),
            fixture.GateWithLanes(AdoptedAt.AddDays(3), 180, 120, 900)
        };
        // Another attempt in the same directory must not contribute to any observed gate.
        fixture.GateWithLanes(AdoptedAt.AddDays(3).AddMinutes(1), 9999, 9999);

        var record = fixture.RecordFiling([whole, scoped], before);
        Assert.Collection(record.Filing.Baselines,
            baseline =>
            {
                Assert.Null(baseline.Line.Class);
                Assert.Equal(new OutcomeMetricBaseline(whole, 1050, 3, null), baseline);
            },
            baseline =>
            {
                Assert.Equal("C", baseline.Line.Class);
                Assert.Equal(new OutcomeMetricBaseline(scoped, 1000, 3, null), baseline);
            });

        Assert.Collection(Evaluate(record, after, AdoptedAt.AddDays(3)),
            result =>
            {
                Assert.Equal(1050d, result.Before);
                Assert.Equal(500d, result.After);
                Assert.Equal(CostGoalOutcomeState.Missed, result.State);
            },
            result =>
            {
                Assert.Equal(1000d, result.Before);
                Assert.Equal(300d, result.After);
                Assert.Equal(CostGoalOutcomeState.Met, result.State);
            });
    }

    [Fact]
    public void MissingSummaries_LeaveWindowsUnfilledWhileAnAbsentClassContributesZero()
    {
        using var fixture = new AttemptFixture();
        var line = ParseLaunches("70%", "; class: C");
        var present = fixture.GateWithLanes(FiledAt.AddDays(-3), 600, 400);
        var otherClass = fixture.Gate(FiledAt.AddDays(-2));
        fixture.WriteLane(otherClass, "unit", AttemptFixture.ClassRecord("c", 500));
        var missing = fixture.Gate(FiledAt.AddDays(-1));

        var shortBaseline = fixture.RecordFiling([line], [present, otherClass, missing]);
        Assert.Equal(new OutcomeMetricBaseline(line, null, 2, "baseline-unavailable"),
            Assert.Single(shortBaseline.Filing.Baselines));
        var oneGateLine = line with { Window = 1 };
        Assert.Equal(new OutcomeMetricBaseline(oneGateLine, 0, 1, null),
            Assert.Single(CostGoalOutcomeMetric.BaselinesAt([oneGateLine], [otherClass, missing], FiledAt)));

        var earlier = fixture.GateWithLanes(FiledAt.AddDays(-5), 600, 400);
        var record = fixture.RecordFiling([line], [earlier, present, otherClass, missing]);
        Assert.Equal(new OutcomeMetricBaseline(line, 1000, 3, null), Assert.Single(record.Filing.Baselines));
        var after = new[]
        {
            fixture.GateWithLanes(AdoptedAt.AddDays(1), 180, 120),
            fixture.Gate(AdoptedAt.AddDays(2)),
            fixture.Gate(AdoptedAt.AddDays(3))
        };

        var pending = Assert.Single(Evaluate(record, after, AdoptedAt.AddDays(3)));
        Assert.Equal(CostGoalOutcomeState.Pending, pending.State);
        Assert.Null(pending.After);
        Assert.Equal(1, pending.AfterSampleSize);

        var expired = Assert.Single(Evaluate(record, after, AdoptedAt.AddDays(7)));
        Assert.Equal(CostGoalOutcomeState.InsufficientData, expired.State);
        Assert.Equal("window-unfilled", expired.Reason);
        Assert.Null(expired.After);
        Assert.Equal(1, expired.AfterSampleSize);
    }

    [Fact]
    public void Parser_AcceptsClassOnProcessLaunches()
    {
        var parsed = CostGoalOutcomeMetric.Parse(
            "## Outcome metric\nmetric: process-launches; direction: decrease; target: 70%; window: 3 gates; class:  C  ");

        Assert.Empty(parsed.Defects);
        Assert.Equal("C", Assert.Single(parsed.Metrics).Class);
    }

    [Theory]
    [InlineData("selection-milliseconds", "C", "does not accept class")]
    [InlineData("process-launches", "", "requires a nonempty class name without whitespace")]
    [InlineData("process-launches", "C D", "requires a nonempty class name without whitespace")]
    [InlineData("process-launches", "C; CLASS: D", "has malformed or unexpected fields")]
    public void Parser_RejectsInvalidClassDeclarations(string metric, string scope, string reason)
    {
        var parsed = CostGoalOutcomeMetric.Parse(
            $"## Outcome metric\nmetric: {metric}; direction: decrease; target: 70%; window: 3 gates; class: {scope}");

        Assert.Empty(parsed.Metrics);
        Assert.Equal($"metric '{metric}' {reason}", Assert.Single(parsed.Defects));
    }

    private static OutcomeMetricLine ParseLaunches(string target, string scope = "")
    {
        var parsed = CostGoalOutcomeMetric.Parse(
            $"## Outcome metric\nmetric: process-launches; direction: decrease; target: {target}; window: 3 gates{scope}");
        Assert.Empty(parsed.Defects);
        return Assert.Single(parsed.Metrics);
    }

    private static IReadOnlyList<CostGoalOutcomeResult> Evaluate(CostGoalOutcomeRecord record,
        IEnumerable<OutcomeGateObservation> gates, DateTimeOffset evaluatedAt) =>
        CostGoalOutcomeVerdict.Evaluate(record, gates, "landed", (_, _) => false, AdoptedAt, evaluatedAt);

    private sealed class AttemptFixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("launch-outcome-").FullName;
        private int serial;

        internal OutcomeGateObservation Gate(DateTimeOffset time)
        {
            var attempt = FormattableString.Invariant($"attempt-0-{time:yyyyMMddHHmmssfff}-{++serial:x32}");
            var directory = Directory.CreateDirectory(Path.Combine(root, "acceptance-gate-attempts", "g"));
            return CostGoalOutcomeBaselineTests.Gate(Path.Combine(directory.FullName, attempt), time, 1);
        }

        internal OutcomeGateObservation GateWithLanes(DateTimeOffset time, int unit, int integration, int other = 0)
        {
            var gate = Gate(time);
            WriteLane(gate, "unit", ClassRecord("C", unit), ClassRecord("c", other));
            WriteLane(gate, "integration", ClassRecord("C", integration));
            return gate;
        }

        internal void WriteLane(OutcomeGateObservation gate, string lane, params string[] records) =>
            File.WriteAllLines($"{gate.Id}.{lane}.launch-lock-summary.txt", records);

        internal static string ClassRecord(string name, int count) => FormattableString.Invariant(
            $"LAUNCH_LOCK_BY_CLASS pid=1 class={name} launches={count} create_ms_total=0 by_entry=GitCli:{count}");

        internal CostGoalOutcomeRecord RecordFiling(IReadOnlyList<OutcomeMetricLine> lines,
            IEnumerable<OutcomeGateObservation> before)
        {
            var store = new CostGoalOutcomeStore(root);
            var goal = GoalId.New();
            store.RecordFiling(goal, new(FiledAt, null, CostGoalOutcomeMetric.BaselinesAt(lines, before, FiledAt)));
            var record = store.Read(goal);
            Assert.NotNull(record);
            return record;
        }

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(root);
    }
}
