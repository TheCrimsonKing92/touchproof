using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its filing records, gates, backlog, and conduct log.
public sealed class CostGoalOutcomeBackScoreTests : IDisposable
{
    private static readonly DateTimeOffset FiledAt = new(2026, 11, 17, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AdoptedAt = FiledAt.AddDays(1);
    private static readonly DateTimeOffset EvaluatedAt = AdoptedAt.AddHours(3);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly OutcomeMetricLine Launches = new("process-launches", "decrease", "30%", 3);
    private static readonly OutcomeMetricLine Cpu = new("gate-test-cpu-seconds", "decrease", "30%", 3);
    private const string Adopted = "adopted-commit";
    private const string VerdictEvent = "cost-goal-outcome-verdict";
    private const string BaselineUnavailable = "baseline-unavailable";
    private const string TargetClass = "SoloRepairWorkflowTests";
    private const string OtherClass = "OtherTests";
    private const string LaterClass = "LaterTests";

    private readonly string root = Directory.CreateTempSubdirectory("cost-goal-backscore-").FullName;
    private readonly CostGoalOutcomeStore store;
    private readonly ConductEventLogWriter events;
    private readonly CostGoalOutcomeSweep sweep;
    private readonly List<string> failures = [];
    private int gateNumber;

    public CostGoalOutcomeBackScoreTests()
    {
        store = new(root);
        events = new(Path.Combine(root, "conduct-events.log"));
        sweep = CreateSweep();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("Reduce launches across the gate.", null)]
    [InlineData("Reduce launches in `SoloRepairWorkflowTests.cs`.", TargetClass)]
    [InlineData("Tune SoloRepairWorkflowTests and rerun SoloRepairWorkflowTests.", TargetClass)]
    [InlineData("Tune SoloRepairWorkflowTests and OtherTests.", null)]
    [InlineData("Tune PrefixSoloRepairWorkflowTests, SoloRepairWorkflowTests_Extra, or otherTests.", null)]
    [InlineData("## Outcome metric\nclass: SoloRepairWorkflowTests\n### Notes\nOtherTests", null)]
    [InlineData("~~~text\nSoloRepairWorkflowTests\n~~~\n```text\nOtherTests\n```", null)]
    [InlineData("## OUTCOME METRIC\nclass: OtherTests\n## Scope\nTune SoloRepairWorkflowTests.", TargetClass)]
    [InlineData("Tune SoloRepairWorkflowTests.\n```\n## Scope\nLaterTests\n```\n## Outcome metric\nOtherTests", TargetClass)]
    public void ClassNamedInBrief_ReturnsOnlyUniqueCandidateInProse(string? brief, string? expected)
    {
        Assert.Equal(expected, CostGoalOutcomeBackScore.ClassNamedInBrief(brief, [TargetClass, OtherClass, LaterClass]));
    }

    [Theory]
    [InlineData(700, true)]
    [InlineData(800, false)]
    public void Run_BackScoresLaunchesForClassNamedInGoalBrief(int after, bool met)
    {
        var originalBaseline = new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source");
        var goal = WriteFinalizedRecord(originalBaseline);
        WriteWindow(FiledAt.AddHours(-1), 1000, other: 1000, className: TargetClass, otherClassName: OtherClass);
        WriteWindow(AdoptedAt, after, other: 1000, className: TargetClass, otherClassName: OtherClass);
        List<GoalId> briefRequests = [];
        var briefSweep = CreateSweep(id =>
        {
            briefRequests.Add(id);
            return $"Reduce launches in `{TargetClass}`.";
        });

        Run(briefSweep);

        Assert.Equal(goal, Assert.Single(briefRequests));
        var scored = store.Read(goal)!;
        var scoped = Launches with { Class = TargetClass };
        var baseline = new OutcomeMetricBaseline(scoped, 1000, 3, null);
        var verdict = new CostGoalOutcomeResult(0, scoped,
            met ? CostGoalOutcomeState.Met : CostGoalOutcomeState.Missed, 1000, after, 3, 3, null);
        Assert.Equal(baseline, Assert.Single(scored.Filing.Baselines));
        Assert.Equal(verdict, Assert.Single(scored.FinalVerdicts));
        var entry = Assert.Single(scored.BackScored);
        Assert.Equal(originalBaseline, entry.OriginalBaseline);
        Assert.Equal(baseline, entry.Recomputed);
        Assert.Equal(verdict, entry.Replacement);
        AssertNoRewrite(goal, briefSweep);
        Assert.Equal(goal, Assert.Single(briefRequests));
    }

    [Theory]
    [InlineData(6000, true)]
    [InlineData(8000, false)]
    public void Run_BackScoresCpuForClassNamedInGoalBrief(int afterMs, bool met)
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Cpu, null, 0, "no-gate-source"));
        WriteWindow(FiledAt.AddHours(-1), null, cpuMilliseconds: (10000, 5000),
            className: TargetClass, otherClassName: OtherClass);
        WriteWindow(AdoptedAt, null, cpuMilliseconds: (afterMs, 5000),
            className: TargetClass, otherClassName: OtherClass);

        Run(CreateSweep(_ => $"Reduce CPU in {TargetClass}."));

        var scored = store.Read(goal)!;
        var scoped = Cpu with { Class = TargetClass };
        Assert.Equal(new OutcomeMetricBaseline(scoped, 10, 3, null), Assert.Single(scored.Filing.Baselines));
        Assert.Equal(new CostGoalOutcomeResult(0, scoped, met ? CostGoalOutcomeState.Met : CostGoalOutcomeState.Missed,
            10, afterMs / 1000.0, 3, 3, null), Assert.Single(scored.FinalVerdicts));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Reduce launches across the gate.")]
    [InlineData("Reduce launches in SoloRepairWorkflowTests and OtherTests.")]
    [InlineData("Reduce launches in LaterTests.")]
    public void Run_WithoutUniquePriorClass_BackScoresWholeGate(string? brief)
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source"));
        WriteWindow(FiledAt.AddHours(-1), 1000, other: 1000, className: TargetClass, otherClassName: OtherClass);
        WriteGate(FiledAt, 1000, className: LaterClass);
        WriteWindow(AdoptedAt, 700, other: 1000, className: TargetClass, otherClassName: OtherClass);

        Run(brief is null ? sweep : CreateSweep(_ => brief));

        var scored = store.Read(goal)!;
        Assert.Equal(new OutcomeMetricBaseline(Launches, 2000, 3, null), Assert.Single(scored.Filing.Baselines));
        Assert.Equal(new CostGoalOutcomeResult(0, Launches, CostGoalOutcomeState.Missed, 2000, 1700, 3, 3,
            "whole-gate totals"), Assert.Single(scored.FinalVerdicts));
    }

    [Fact]
    public void Run_WhenBriefNamesDifferentClass_KeepsDeclaredClass()
    {
        var declared = Launches with { Class = OtherClass };
        var inferred = Launches with { Class = TargetClass };
        var goal = WriteFinalizedRecord(new(declared, null, 0, BaselineUnavailable),
            new(Launches, null, 0, BaselineUnavailable));
        WriteWindow(FiledAt.AddHours(-1), 1000, other: 1200, className: TargetClass, otherClassName: OtherClass);
        WriteWindow(AdoptedAt, 700, other: 1200, className: TargetClass, otherClassName: OtherClass);

        Run(CreateSweep(_ => $"Reduce launches in {TargetClass}."));

        var scored = store.Read(goal)!;
        Assert.Collection(scored.Filing.Baselines,
            baseline => Assert.Equal(new OutcomeMetricBaseline(declared, 1200, 3, null), baseline),
            baseline => Assert.Equal(new OutcomeMetricBaseline(inferred, 1000, 3, null), baseline));
        Assert.Collection(scored.FinalVerdicts,
            final => Assert.Equal(new CostGoalOutcomeResult(0, declared, CostGoalOutcomeState.Missed, 1200, 1200, 3, 3, null), final),
            final => Assert.Equal(new CostGoalOutcomeResult(1, inferred, CostGoalOutcomeState.Met, 1000, 700, 3, 3, null), final));
    }

    [Fact]
    public void Run_WithBriefAndNonNullBaseline_LeavesRecordByteIdentical()
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, 42, 3, BaselineUnavailable));
        WriteWindow(FiledAt.AddHours(-1), 1000, className: TargetClass);
        WriteWindow(AdoptedAt, 700, className: TargetClass);

        AssertNoRewrite(goal, CreateSweep(_ => $"Reduce launches in {TargetClass}."));
        Assert.Empty(store.Read(goal)!.BackScored);
    }

    [Fact]
    public void Run_WithOnlyDeclaredClass_RecoversWithoutReadingBrief()
    {
        var declared = Launches with { Class = TargetClass };
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(declared, null, 0, BaselineUnavailable));
        WriteWindow(FiledAt.AddHours(-1), 1000, className: TargetClass);
        WriteWindow(AdoptedAt, 700, className: TargetClass);

        Run(CreateSweep(_ => throw new InvalidOperationException("Brief source should not be called.")));

        var scored = store.Read(goal)!;
        Assert.Equal(new OutcomeMetricBaseline(declared, 1000, 3, null), Assert.Single(scored.Filing.Baselines));
        Assert.Equal(new CostGoalOutcomeResult(0, declared, CostGoalOutcomeState.Met, 1000, 700, 3, 3, null),
            Assert.Single(scored.FinalVerdicts));
    }

    [Theory]
    [InlineData(6000, true)]
    [InlineData(8000, false)]
    public void Run_BackScoresCpuTotalsAndClassAndLeavesSecondSweepUnchanged(int afterMs, bool met)
    {
        var scoped = Cpu with { Class = "C" };
        var goal = WriteFinalizedRecord(new(Cpu, null, 0, "no-gate-source"), new(scoped, null, 0, BaselineUnavailable));
        var original = store.Read(goal)!;
        WriteGate(FiledAt.AddMinutes(-3), null, cpuMilliseconds: (9000, 10000));
        WriteGate(FiledAt.AddMinutes(-2), null, cpuMilliseconds: (10000, 10000));
        WriteGate(FiledAt.AddMinutes(-1), null, cpuMilliseconds: (11000, 10000));
        WriteGate(FiledAt, null, cpuMilliseconds: (0, 0));
        WriteWindow(AdoptedAt, null, cpuMilliseconds: (afterMs, 10000));

        var gateAtFiling = Assert.Single(sweep.GateLedger.Read(EvaluatedAt), gate => gate.RecordedAt == FiledAt);
        Assert.Equal(0d, CostGoalOutcomeMetric.Sample(Cpu.Name, gateAtFiling));
        Run();

        var scored = store.Read(goal)!;
        var after = afterMs / 1000.0;
        var classState = met ? CostGoalOutcomeState.Met : CostGoalOutcomeState.Missed;
        Assert.Collection(scored.FinalVerdicts,
            total => Assert.Equal(new CostGoalOutcomeResult(0, Cpu, CostGoalOutcomeState.Missed, 20, after + 10, 3, 3,
                "whole-gate totals"), total),
            byClass => Assert.Equal(new CostGoalOutcomeResult(1, scoped, classState, 10, after, 3, 3, null), byClass));
        Assert.Equal(original.FinalVerdicts.ToArray(), scored.BackScored.Select(entry => entry.Original).ToArray());
        Assert.Equal(original.Filing.Baselines.ToArray(), scored.BackScored.Select(entry => entry.OriginalBaseline).ToArray());
        Assert.All(scored.BackScored, entry =>
        {
            Assert.Equal("back-scored", entry.Provenance);
            Assert.Equal(scored.Filing.Baselines[entry.LineIndex], entry.Recomputed);
            Assert.Equal(scored.FinalVerdicts[entry.LineIndex], entry.Replacement);
        });
        Assert.Collection(ReadVerdictEvents(),
            total => Assert.Equal($"outcome-verdict:{goal}:0:missed:back-scored", total.EventId),
            byClass => Assert.Equal($"outcome-verdict:{goal}:1:{(met ? "met" : "missed")}:back-scored", byClass.EventId));
        AssertNoRewrite(goal);
    }

    [Theory]
    [InlineData(700, true)]
    [InlineData(800, false)]
    public void Run_ReplacesBaselineUnavailableVerdictAndEmitsProvenance(int after, bool met)
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source"));
        var original = store.Read(goal)!;
        WriteOriginalEvent(goal);
        var originalEvent = Assert.Single(ReadVerdictEvents());
        WriteGate(FiledAt.AddMinutes(-3), 900);
        WriteGate(FiledAt.AddMinutes(-2), 1000);
        WriteGate(FiledAt.AddMinutes(-1), 1100);
        WriteGate(FiledAt, 9000);
        WriteWindow(AdoptedAt, after);

        Run();

        var scored = store.Read(goal)!;
        var final = Assert.Single(scored.FinalVerdicts);
        Assert.Equal(met ? CostGoalOutcomeState.Met : CostGoalOutcomeState.Missed, final.State);
        Assert.Equal(1000d, final.Before);
        Assert.Equal((double)after, final.After);
        Assert.Equal(3, final.BeforeSampleSize);
        Assert.Equal(3, final.AfterSampleSize);
        Assert.Equal(0, Assert.Single(scored.EmittedLines));
        var entry = Assert.Single(scored.BackScored);
        Assert.Equal(0, entry.LineIndex);
        Assert.Equal(Assert.Single(original.FinalVerdicts), entry.Original);
        Assert.Equal(Assert.Single(original.Filing.Baselines), entry.OriginalBaseline);
        Assert.Equal(new OutcomeMetricBaseline(Launches, 1000, 3, null), entry.Recomputed);
        Assert.Equal(entry.Recomputed, Assert.Single(scored.Filing.Baselines));
        Assert.Equal("back-scored", entry.Provenance);
        Assert.Equal(final, entry.Replacement);
        Assert.Collection(ReadVerdictEvents(),
            row => Assert.Equal(originalEvent, row),
            row =>
            {
                Assert.Equal($"outcome-verdict:{goal}:0:{(met ? "met" : "missed")}:back-scored", row.EventId);
                Assert.Contains("provenance=back-scored", row.Detail);
            });
    }

    [Theory]
    [InlineData(nameof(CostGoalOutcomeState.Met), BaselineUnavailable)]
    [InlineData(nameof(CostGoalOutcomeState.Missed), BaselineUnavailable)]
    [InlineData(nameof(CostGoalOutcomeState.InsufficientData), "window-unfilled")]
    [InlineData(nameof(CostGoalOutcomeState.InsufficientData), "zero-baseline")]
    public void Run_LeavesOtherFinalVerdictsByteIdentical(string state, string reason)
    {
        var goal = WriteFinalizedRecord(new(Launches, null, 0, BaselineUnavailable), new(Cpu, null, 0, BaselineUnavailable));
        var record = store.Read(goal)!;
        var verdict = Enum.Parse<CostGoalOutcomeState>(state);
        store.Write(goal, record with
        {
            FinalVerdicts = record.FinalVerdicts.Select(final => final with { State = verdict, Reason = reason }).ToArray()
        });
        WriteWindow(FiledAt.AddHours(-1), 1000, cpuMilliseconds: (10000, 0), className: TargetClass);
        WriteWindow(AdoptedAt, 700, cpuMilliseconds: (6000, 0), className: TargetClass);

        AssertNoRewrite(goal, CreateSweep(_ => $"Reduce launches and CPU in {TargetClass}."));
        Assert.Empty(store.Read(goal)!.BackScored);
        Assert.Empty(ReadVerdictEvents());
    }

    [Fact]
    public void Run_LeavesBaselineUnavailableWhenPriorSummariesAreMissing()
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, null, 0, BaselineUnavailable));
        WriteWindow(FiledAt.AddHours(-1), null);
        WriteWindow(AdoptedAt, 700);
        var gates = sweep.GateLedger.Read(EvaluatedAt);
        Assert.Equal(3, gates.Count(gate => gate.RecordedAt < FiledAt));
        var original = store.Read(goal)!;
        Assert.Same(original, CostGoalOutcomeBackScore.Recover(original, gates));

        AssertNoRewrite(goal);
        Assert.Empty(ReadVerdictEvents());
    }

    [Fact]
    public void Run_LeavesCpuBaselineUnavailableWhenPriorSummariesHaveOnlyLaunches()
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Cpu, null, 0, "no-gate-source"));
        WriteWindow(FiledAt.AddHours(-1), 1000);
        WriteWindow(AdoptedAt, null, cpuMilliseconds: (6000, 0));
        var gates = sweep.GateLedger.Read(EvaluatedAt);
        var prior = gates.Where(gate => gate.RecordedAt < FiledAt).ToArray();
        Assert.Equal(3, prior.Length);
        Assert.All(prior, gate =>
        {
            Assert.Equal(1000d, CostGoalOutcomeMetric.Sample(Launches.Name, gate));
            Assert.Null(CostGoalOutcomeMetric.Sample(Cpu.Name, gate));
        });
        var original = store.Read(goal)!;
        Assert.True(CostGoalOutcomeBackScore.HasEligibleLine(original));
        Assert.Same(original, CostGoalOutcomeBackScore.Recover(original, gates));

        AssertNoRewrite(goal);
        Assert.Empty(store.Read(goal)!.BackScored);
        Assert.Empty(ReadVerdictEvents());
    }

    [Fact]
    public void Run_DistinguishesRecordedClassFromWholeGateTotalsAndKeepsOtherLines()
    {
        var scoped = Launches with { Class = "C" };
        var goal = WriteFinalizedRecord(
            new(scoped, null, 0, BaselineUnavailable),
            new(Launches, null, 0, "no-gate-source"),
            new(Cpu, null, 0, "no-gate-source"),
            new(Launches, 42, 1, null),
            new(Launches, null, 0, "awaiting-integration"));
        var original = store.Read(goal)!;
        WriteWindow(FiledAt.AddHours(-1), 1000, other: 1000, cpuMilliseconds: (10000, 5000));
        WriteWindow(AdoptedAt, 700, other: 1000, cpuMilliseconds: (6000, 3000));

        Run();

        var scored = store.Read(goal)!;
        Assert.Equal(new OutcomeMetricBaseline(scoped, 1000, 3, null), scored.Filing.Baselines[0]);
        Assert.Equal(new OutcomeMetricBaseline(Launches, 2000, 3, null), scored.Filing.Baselines[1]);
        Assert.Equal(new OutcomeMetricBaseline(Cpu, 15, 3, null), scored.Filing.Baselines[2]);
        Assert.Equal(new CostGoalOutcomeResult(0, scoped, CostGoalOutcomeState.Met, 1000, 700, 3, 3, null),
            scored.FinalVerdicts[0]);
        Assert.Equal(new CostGoalOutcomeResult(1, Launches, CostGoalOutcomeState.Missed, 2000, 1700, 3, 3,
            "whole-gate totals"), scored.FinalVerdicts[1]);
        Assert.Equal(new CostGoalOutcomeResult(2, Cpu, CostGoalOutcomeState.Met, 15, 9, 3, 3, "whole-gate totals"),
            scored.FinalVerdicts[2]);
        Assert.Equal(original.FinalVerdicts.Skip(3).ToArray(), scored.FinalVerdicts.Skip(3).ToArray());
        Assert.Equal(original.Filing.Baselines.Skip(3).ToArray(), scored.Filing.Baselines.Skip(3).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, scored.BackScored.Select(entry => entry.LineIndex).ToArray());
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, scored.EmittedLines.Order().ToArray());
        Assert.Equal(3, ReadVerdictEvents().Length);
    }

    [Fact]
    public void Run_ResumesPendingReplacementAndLeavesCompletedRecordByteIdentical()
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source"));
        var original = Assert.Single(store.Read(goal)!.FinalVerdicts);
        WriteWindow(FiledAt.AddHours(-1), 1000);
        WriteGate(AdoptedAt, 700);

        Run();

        var pending = store.Read(goal)!;
        Assert.Empty(pending.FinalVerdicts);
        Assert.Empty(pending.EmittedLines);
        Assert.Equal(CostGoalOutcomeState.Pending, Assert.Single(pending.PendingResults).State);
        var entry = Assert.Single(pending.BackScored);
        Assert.Equal(original, entry.Original);
        Assert.Equal(1000d, entry.Recomputed.Value);
        Assert.Null(entry.Replacement);
        AssertNoRewrite(goal);
        Assert.Empty(ReadVerdictEvents());

        WriteGate(AdoptedAt.AddMinutes(1), 700);
        WriteGate(AdoptedAt.AddMinutes(2), 700);
        Run();

        var scored = store.Read(goal)!;
        var replacement = Assert.Single(scored.FinalVerdicts);
        Assert.Equal(CostGoalOutcomeState.Met, replacement.State);
        Assert.Equal(entry with { Replacement = replacement }, Assert.Single(scored.BackScored));
        Assert.Empty(scored.PendingResults);
        Assert.Single(ReadVerdictEvents());
        AssertNoRewrite(goal);
        Assert.Single(ReadVerdictEvents());
    }

    [Fact]
    public void Run_PendingWholeGateLaunches_RescopesBeforeFinalizingOnNextSweep()
    {
        var originalBaseline = new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source");
        var goal = WriteFinalizedRecord(originalBaseline);
        var original = Assert.Single(store.Read(goal)!.FinalVerdicts);
        WriteWindow(FiledAt.AddHours(-1), 1000, other: 1000, className: TargetClass, otherClassName: OtherClass);
        WriteGate(AdoptedAt, 700, other: 1000, className: TargetClass, otherClassName: OtherClass);
        Run();

        var pending = store.Read(goal)!;
        var wholeGate = new OutcomeMetricBaseline(Launches, 2000, 3, null);
        Assert.Equal(wholeGate, Assert.Single(pending.Filing.Baselines));
        Assert.Equal(CostGoalOutcomeState.Pending, Assert.Single(pending.PendingResults).State);
        Assert.Equal(new CostGoalOutcomeBackScoreEntry(0, original, originalBaseline, wholeGate, "back-scored"),
            Assert.Single(pending.BackScored));

        List<GoalId> briefRequests = [];
        var briefSweep = CreateSweep(id =>
        {
            briefRequests.Add(id);
            return $"Reduce launches in {TargetClass}.";
        });
        Run(briefSweep);

        var rescoped = store.Read(goal)!;
        var scoped = Launches with { Class = TargetClass };
        var baseline = new OutcomeMetricBaseline(scoped, 1000, 3, null);
        var entry = Assert.Single(rescoped.BackScored);
        Assert.Equal(baseline, Assert.Single(rescoped.Filing.Baselines));
        Assert.Equal(new CostGoalOutcomeBackScoreEntry(0, original, originalBaseline, baseline, "back-scored"), entry);
        Assert.Empty(rescoped.PendingResults);
        Assert.Empty(rescoped.FinalVerdicts);
        Assert.Empty(rescoped.EmittedLines);
        Assert.Empty(ReadVerdictEvents());
        Assert.Equal(goal, Assert.Single(briefRequests));

        WriteGate(AdoptedAt.AddMinutes(1), 700, other: 1000, className: TargetClass, otherClassName: OtherClass);
        WriteGate(AdoptedAt.AddMinutes(2), 700, other: 1000, className: TargetClass, otherClassName: OtherClass);
        Run(briefSweep);

        var scored = store.Read(goal)!;
        var final = new CostGoalOutcomeResult(0, scoped, CostGoalOutcomeState.Met, 1000, 700, 3, 3, null);
        Assert.Equal(final, Assert.Single(scored.FinalVerdicts));
        Assert.Equal(entry with { Replacement = final }, Assert.Single(scored.BackScored));
        Assert.Empty(scored.PendingResults);
        Assert.Equal($"outcome-verdict:{goal}:0:met:back-scored", Assert.Single(ReadVerdictEvents()).EventId);
        AssertNoRewrite(goal, briefSweep);
        Assert.Equal(goal, Assert.Single(briefRequests));
    }

    [Fact]
    public void Run_PendingWholeGateCpu_RescopesToRecordedClassSamples()
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Cpu, null, 0, "no-gate-source"));
        WriteWindow(FiledAt.AddHours(-1), null, cpuMilliseconds: (10000, 5000),
            className: TargetClass, otherClassName: OtherClass);
        WriteGate(AdoptedAt, null, cpuMilliseconds: (6000, 5000), className: TargetClass, otherClassName: OtherClass);
        Run();

        var pending = store.Read(goal)!;
        var entry = Assert.Single(pending.BackScored);
        Assert.Equal(new OutcomeMetricBaseline(Cpu, 15, 3, null), entry.Recomputed);
        Assert.Null(entry.Replacement);
        Assert.Equal(CostGoalOutcomeState.Pending, Assert.Single(pending.PendingResults).State);

        Run(CreateSweep(_ => $"Reduce CPU in {TargetClass}."));

        var rescoped = store.Read(goal)!;
        var baseline = new OutcomeMetricBaseline(Cpu with { Class = TargetClass }, 10, 3, null);
        Assert.Equal(baseline, Assert.Single(rescoped.Filing.Baselines));
        Assert.Equal(entry with { Recomputed = baseline }, Assert.Single(rescoped.BackScored));
        Assert.Empty(rescoped.PendingResults);
        Assert.Empty(rescoped.FinalVerdicts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Run_FinalWholeGateLine_LeavesRecordByteIdentical(bool hasReplacement)
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source"));
        WriteWindow(FiledAt.AddHours(-1), 1000, other: 1000, className: TargetClass, otherClassName: OtherClass);
        WriteWindow(AdoptedAt, 700, other: 1000, className: TargetClass, otherClassName: OtherClass);
        Run();

        var scored = store.Read(goal)!;
        var entry = Assert.Single(scored.BackScored);
        Assert.Equal(Assert.Single(scored.FinalVerdicts), entry.Replacement);
        Assert.Null(entry.Recomputed.Line.Class);
        if (!hasReplacement)
            store.Write(goal, scored with { BackScored = [entry with { Replacement = null }] });

        List<GoalId> briefRequests = [];
        AssertNoRewrite(goal, CreateSweep(id =>
        {
            briefRequests.Add(id);
            return $"Reduce launches in {TargetClass} and {OtherClass}.";
        }));
        Assert.Equal(goal, Assert.Single(briefRequests));
    }

    [Fact]
    public void Run_FinalWholeGateLine_RescoresOnceOnBriefNamedClass()
    {
        var goal = BackScoreWholeGateLaunches();
        var wholeGate = Assert.Single(store.Read(goal)!.BackScored);
        Assert.Equal(new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source"), wholeGate.OriginalBaseline);
        Assert.Equal(new OutcomeMetricBaseline(Launches, 2000, 3, null), wholeGate.Recomputed);
        var wholeGateVerdict = new CostGoalOutcomeResult(0, Launches, CostGoalOutcomeState.Missed, 2000, 1700,
            3, 3, "whole-gate totals");
        Assert.Equal(wholeGateVerdict, wholeGate.Replacement);
        var originalEvent = Assert.Single(ReadVerdictEvents());
        Assert.Equal($"outcome-verdict:{goal}:0:missed:back-scored", originalEvent.EventId);

        List<GoalId> briefRequests = [];
        Run(CreateSweep(id =>
        {
            briefRequests.Add(id);
            return $"Reduce launches in {TargetClass}.";
        }));

        Assert.Equal(goal, Assert.Single(briefRequests));
        var scored = store.Read(goal)!;
        var scoped = Launches with { Class = TargetClass };
        var baseline = new OutcomeMetricBaseline(scoped, 1000, 3, null);
        var verdict = new CostGoalOutcomeResult(0, scoped, CostGoalOutcomeState.Met, 1000, 700, 3, 3,
            $"class {TargetClass}");
        Assert.Equal(baseline, Assert.Single(scored.Filing.Baselines));
        Assert.Equal(verdict, Assert.Single(scored.FinalVerdicts));
        Assert.Equal(new CostGoalOutcomeBackScoreEntry(0, wholeGateVerdict, wholeGate.Recomputed, baseline,
            "class-rescored", Replacement: verdict, Prior: wholeGate), Assert.Single(scored.BackScored));
        Assert.Equal(0, Assert.Single(scored.EmittedLines));
        Assert.Collection(ReadVerdictEvents(),
            row => Assert.Equal(originalEvent, row),
            row =>
            {
                Assert.Equal($"outcome-verdict:{goal}:0:met:class-rescored", row.EventId);
                Assert.Contains($"reason=class {TargetClass} provenance=class-rescored", row.Detail);
            });
    }

    [Theory]
    [InlineData("Reduce launches across the gate.")]
    [InlineData("Reduce launches in " + TargetClass + " and " + OtherClass + ".")]
    [InlineData("Reduce launches in " + LaterClass + ".")]
    public void Run_FinalWholeGateLineWithoutUniquePriorClass_LeavesRecordByteIdentical(string brief)
    {
        var goal = BackScoreWholeGateLaunches();
        WriteGate(FiledAt, 1000, className: LaterClass);

        List<GoalId> briefRequests = [];
        AssertNoRewrite(goal, CreateSweep(id =>
        {
            briefRequests.Add(id);
            return brief;
        }));
        Assert.Equal(goal, Assert.Single(briefRequests));
    }

    [Fact]
    public void Run_FinalWholeGateLineWithNullClassRecompute_LeavesRecordByteIdentical()
    {
        var originalBaseline = new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source");
        var goal = WriteFinalizedRecord(originalBaseline);
        var original = store.Read(goal)!;
        var wholeGate = new OutcomeMetricBaseline(Launches, 2000, 3, null);
        var final = new CostGoalOutcomeResult(0, Launches, CostGoalOutcomeState.Missed, 2000, 1700, 3, 3,
            "whole-gate totals");
        var entry = new CostGoalOutcomeBackScoreEntry(0, Assert.Single(original.FinalVerdicts), originalBaseline,
            wholeGate, "back-scored", Replacement: final);
        store.Write(goal, original with
        {
            Filing = original.Filing with { Baselines = [wholeGate] },
            FinalVerdicts = [final],
            BackScored = [entry]
        });
        WriteGate(FiledAt.AddHours(-1), 1000, other: 1000, className: TargetClass, otherClassName: OtherClass);

        List<GoalId> briefRequests = [];
        AssertNoRewrite(goal, CreateSweep(id =>
        {
            briefRequests.Add(id);
            return $"Reduce launches in {TargetClass}.";
        }));
        Assert.Equal(goal, Assert.Single(briefRequests));
    }

    [Fact]
    public void Run_ClassRescoredLine_SecondSweepLeavesRecordAndEventsUnchanged()
    {
        var goal = BackScoreWholeGateLaunches();
        List<GoalId> briefRequests = [];
        var briefSweep = CreateSweep(id =>
        {
            briefRequests.Add(id);
            return $"Reduce launches in {TargetClass}.";
        });

        Run(briefSweep);
        Assert.NotNull(Assert.Single(store.Read(goal)!.BackScored).Prior);
        Assert.Single(ReadVerdictEvents(), row => row.EventId == $"outcome-verdict:{goal}:0:met:class-rescored");

        AssertNoRewrite(goal, briefSweep);
        Assert.Equal(goal, Assert.Single(briefRequests));
    }

    [Fact]
    public void Run_PendingBackScoreWithDeclaredClass_LeavesRecordByteIdentical()
    {
        var scoped = Launches with { Class = TargetClass };
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(scoped, null, 0, "no-gate-source"));
        WriteWindow(FiledAt.AddHours(-1), 1000, other: 1000, className: TargetClass, otherClassName: OtherClass);
        WriteGate(AdoptedAt, 700, className: TargetClass, otherClassName: OtherClass);
        Run();

        var pending = store.Read(goal)!;
        var entry = Assert.Single(pending.BackScored);
        Assert.Equal(scoped, Assert.Single(pending.Filing.Baselines).Line);
        Assert.Null(entry.Replacement);
        Assert.Equal(CostGoalOutcomeState.Pending, Assert.Single(pending.PendingResults).State);
        AssertNoRewrite(goal, CreateSweep(_ => throw new InvalidOperationException("Declared class requested the brief.")));

        // The filing's declared class also takes precedence over a classless entry.
        var classless = entry.Recomputed with { Line = Launches };
        store.Write(goal, pending with { BackScored = [entry with { Recomputed = classless }] });
        AssertNoRewrite(goal, CreateSweep(_ => throw new InvalidOperationException("Declared class requested the brief.")));
    }

    [Theory]
    [InlineData("Reduce launches across the gate.")]
    [InlineData("Reduce launches in " + TargetClass + " and " + OtherClass + ".")]
    [InlineData("Reduce launches in " + LaterClass + ".")]
    public void Run_PendingBackScoreWithoutUniquePriorClass_LeavesRecordByteIdentical(string brief)
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source"));
        WriteWindow(FiledAt.AddHours(-1), 1000, other: 1000, className: TargetClass, otherClassName: OtherClass);
        WriteGate(FiledAt, 1000, className: LaterClass, otherClassName: OtherClass);
        WriteGate(AdoptedAt, 700, className: TargetClass, otherClassName: OtherClass);
        Run();

        var pending = store.Read(goal)!;
        var entry = Assert.Single(pending.BackScored);
        Assert.Equal(new OutcomeMetricBaseline(Launches, 2000, 3, null), entry.Recomputed);
        Assert.Null(entry.Replacement);
        Assert.Equal(CostGoalOutcomeState.Pending, Assert.Single(pending.PendingResults).State);
        List<GoalId> briefRequests = [];
        AssertNoRewrite(goal, CreateSweep(id =>
        {
            briefRequests.Add(id);
            return brief;
        }));
        Assert.Equal(goal, Assert.Single(briefRequests));
    }

    [Fact]
    public void Run_PendingBackScoreWithTooFewPriorSamples_LeavesRecordByteIdentical()
    {
        var originalBaseline = new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source");
        var goal = WriteFinalizedRecord(originalBaseline);
        var original = store.Read(goal)!;
        var wholeGate = new OutcomeMetricBaseline(Launches, 2000, 3, null);
        var entry = new CostGoalOutcomeBackScoreEntry(0, Assert.Single(original.FinalVerdicts), originalBaseline,
            wholeGate, "back-scored");
        store.Write(goal, original with
        {
            Filing = original.Filing with { Baselines = [wholeGate] },
            FinalVerdicts = [],
            EmittedLines = [],
            BackScored = [entry]
        });
        WriteGate(FiledAt.AddHours(-1), 1000, other: 1000, className: TargetClass, otherClassName: OtherClass);
        WriteGate(AdoptedAt, 700, className: TargetClass, otherClassName: OtherClass);
        Run();
        Assert.Equal(CostGoalOutcomeState.Pending, Assert.Single(store.Read(goal)!.PendingResults).State);

        List<GoalId> briefRequests = [];
        AssertNoRewrite(goal, CreateSweep(id =>
        {
            briefRequests.Add(id);
            return $"Reduce launches in {TargetClass}.";
        }));
        Assert.Equal(goal, Assert.Single(briefRequests));
        Assert.Equal(entry, Assert.Single(store.Read(goal)!.BackScored));
    }

    [Fact]
    public void Run_EmitsReplacementWithSameVerdictStateAsOriginal()
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source"));
        WriteOriginalEvent(goal);
        WriteWindow(FiledAt.AddHours(-1), 0);
        WriteWindow(AdoptedAt, 700);

        Run();

        var scored = store.Read(goal)!;
        var final = Assert.Single(scored.FinalVerdicts);
        Assert.Equal(CostGoalOutcomeState.InsufficientData, final.State);
        Assert.Equal("zero-baseline (whole-gate totals)", final.Reason);
        Assert.Equal(final, Assert.Single(scored.BackScored).Replacement);
        Assert.Collection(ReadVerdictEvents(),
            row => Assert.Equal($"outcome-verdict:{goal}:0:insufficient-data", row.EventId),
            row => Assert.Equal($"outcome-verdict:{goal}:0:insufficient-data:back-scored", row.EventId));
    }

    [Fact]
    public void Store_ReadsLegacyRecordWithoutBackScoredList()
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source"));
        var record = store.Read(goal)!;
        File.WriteAllText(RecordPath(goal), JsonSerializer.Serialize(new
        {
            record.Filing, record.FinalVerdicts, record.EmittedLines, record.BacklogNote, record.BacklogApplied,
            record.Adoption, record.PendingResults
        }, Json));

        var legacy = store.Read(goal)!;
        Assert.Empty(legacy.BackScored);
        Assert.Equal(Assert.Single(record.FinalVerdicts), Assert.Single(legacy.FinalVerdicts));
        Assert.Equal(Assert.Single(record.Filing.Baselines), Assert.Single(legacy.Filing.Baselines));
    }

    private GoalId BackScoreWholeGateLaunches()
    {
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, null, 0, "no-gate-source"));
        WriteWindow(FiledAt.AddHours(-1), 1000, other: 1000, className: TargetClass, otherClassName: OtherClass);
        WriteWindow(AdoptedAt, 700, other: 1000, className: TargetClass, otherClassName: OtherClass);
        Run();
        return goal;
    }

    private GoalId WriteFinalizedRecord(params OutcomeMetricBaseline[] baselines)
    {
        var goal = GoalId.New();
        var finals = baselines.Select((baseline, index) => new CostGoalOutcomeResult(index, baseline.Line,
            CostGoalOutcomeState.InsufficientData, baseline.Value, 800, baseline.SampleSize, 3,
            BaselineUnavailable)).ToArray();
        store.Write(goal, new(new(FiledAt, null, baselines), finals, finals.Select(final => final.LineIndex).ToArray(),
            null, false) { Adoption = new(Adopted, Adopted, AdoptedAt) });
        return goal;
    }

    private void WriteWindow(DateTimeOffset first, int? launches, int other = 0,
        (int ClassC, int LowercaseC)? cpuMilliseconds = null, string className = "C", string otherClassName = "c")
    {
        for (var i = 0; i < 3; i++)
            WriteGate(first.AddMinutes(i), launches, other, cpuMilliseconds, className, otherClassName);
    }

    private void WriteGate(DateTimeOffset time, int? launches, int other = 0,
        (int ClassC, int LowercaseC)? cpuMilliseconds = null, string className = "C", string otherClassName = "c")
    {
        var attempt = FormattableString.Invariant($"fixture-gate-{time:yyyyMMddHHmmssfff}-{++gateNumber:x32}");
        var directory = Directory.CreateDirectory(Path.Combine(root, "acceptance-gate-attempts", "fixture"));
        var prefix = Path.Combine(directory.FullName, attempt);
        var plan = new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, attempt, ["test-lane"], [])
        {
            SelectedExecution = CostGoalOutcomeBaselineTests.Selection(10, 10, null)
        };
        File.WriteAllText(prefix + AcceptanceGateLanePlan.ArtifactSuffix, plan.ToJson());
        var result = new AcceptanceVerificationResult(true, false, 0, null, TestResultPaths: [prefix + ".trx"]);
        AcceptanceAttemptResultRecord.Write(prefix + ".result.json",
            AcceptanceAttemptResultRecord.ForVerification(result, null, Adopted));

        var ledger = Path.Combine(root, AcceptanceGateOutcomeLedger.FileName);
        if (gateNumber == 1)
            SharedJsonlFile.AppendLine(ledger, """{"kind":"backfill-complete"}""");
        var selection = plan.SelectedExecution!;
        var row = new AcceptanceGateOutcomeObservation(attempt, directory.Name, time, time, Adopted, selection.Mode,
            selection.FullGateReason, selection.ExecutedClassCount, selection.SelectionMilliseconds, "Passed");
        SharedJsonlFile.AppendLine(ledger, JsonSerializer.Serialize(row, Json));

        List<string> lines = [];
        if (launches is { } count)
            lines.AddRange([ClassRecord(className, count), ClassRecord(otherClassName, other)]);
        if (cpuMilliseconds is { } cpu)
            lines.AddRange([CpuClassRecord(className, cpu.ClassC), CpuClassRecord(otherClassName, cpu.LowercaseC)]);
        if (lines.Count > 0)
            File.WriteAllLines(prefix + ".test-lane.launch-lock-summary.txt", lines);
    }

    private static string ClassRecord(string name, int count) => FormattableString.Invariant(
        $"LAUNCH_LOCK_BY_CLASS pid=1 class={name} launches={count} create_ms_total=0 by_entry=GitCli:{count}");

    private static string CpuClassRecord(string name, int milliseconds) => FormattableString.Invariant(
        $"LAUNCH_LOCK_CPU_BY_CLASS pid=1 class={name} child_cpu_ms={milliseconds:F3} inproc_cpu_ms_apportioned=0.000");

    private void WriteOriginalEvent(GoalId goal) =>
        Assert.True(events.AppendRequired(VerdictEvent, goal.Value,
            $"OUTCOME_VERDICT goal={goal} line=1 verdict=insufficient-data reason=baseline-unavailable",
            timestamp: EvaluatedAt.AddMinutes(-1), eventId: $"outcome-verdict:{goal}:0:insufficient-data"));

    private ConductEventRecord[] ReadVerdictEvents() => !File.Exists(events.CurrentPath) ? [] :
        File.ReadLines(events.CurrentPath).Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, Json)!)
            .Where(row => row.EventKind == VerdictEvent).ToArray();

    private string RecordPath(GoalId goal) => Path.Combine(root, "cost-goal-outcomes", $"{goal}.json");

    private CostGoalOutcomeSweep CreateSweep(Func<GoalId, string?>? readBrief = null) =>
        new(root, store, () => (new BacklogStore(Path.Combine(root, "backlog.db")), events),
            _ => null, () => [], (_, _) => false, failures.Add, readBrief: readBrief);

    private void Run(CostGoalOutcomeSweep? selectedSweep = null)
    {
        (selectedSweep ?? sweep).Run(() => EvaluatedAt);
        Assert.Empty(failures);
    }

    private void AssertNoRewrite(GoalId goal, CostGoalOutcomeSweep? selectedSweep = null)
    {
        var path = RecordPath(goal);
        File.SetLastWriteTimeUtc(path, FiledAt.UtcDateTime);
        var modified = File.GetLastWriteTimeUtc(path);
        var contents = File.ReadAllBytes(path);
        var previousEvents = ReadVerdictEvents();

        Run(selectedSweep);

        Assert.Equal(contents, File.ReadAllBytes(path));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
        Assert.Equal(previousEvents, ReadVerdictEvents());
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(root);
}
