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
    private const string Adopted = "adopted-commit";
    private const string VerdictEvent = "cost-goal-outcome-verdict";
    private const string BaselineUnavailable = "baseline-unavailable";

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
        var backlog = new BacklogStore(Path.Combine(root, "backlog.db"));
        sweep = new(root, store, () => (backlog, events), _ => null, () => [], (_, _) => false, failures.Add);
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
        var goal = WriteFinalizedRecord(new OutcomeMetricBaseline(Launches, null, 0, BaselineUnavailable));
        var record = store.Read(goal)!;
        var final = Assert.Single(record.FinalVerdicts);
        store.Write(goal, record with
        {
            FinalVerdicts = [final with { State = Enum.Parse<CostGoalOutcomeState>(state), Reason = reason }]
        });
        WriteWindow(FiledAt.AddHours(-1), 1000);
        WriteWindow(AdoptedAt, 700);

        AssertNoRewrite(goal);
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
    public void Run_DistinguishesRecordedClassFromWholeGateTotalsAndKeepsOtherLines()
    {
        var scoped = Launches with { Class = "C" };
        var goal = WriteFinalizedRecord(
            new(scoped, null, 0, BaselineUnavailable),
            new(Launches, null, 0, "no-gate-source"),
            new(Launches with { Name = "gate-test-cpu-seconds" }, null, 0, "no-gate-source"),
            new(Launches, 42, 1, null),
            new(Launches, null, 0, "awaiting-integration"));
        var original = store.Read(goal)!;
        WriteWindow(FiledAt.AddHours(-1), 1000, other: 1000);
        WriteWindow(AdoptedAt, 700, other: 1000);

        Run();

        var scored = store.Read(goal)!;
        Assert.Equal(new OutcomeMetricBaseline(scoped, 1000, 3, null), scored.Filing.Baselines[0]);
        Assert.Equal(new OutcomeMetricBaseline(Launches, 2000, 3, null), scored.Filing.Baselines[1]);
        Assert.Equal(new CostGoalOutcomeResult(0, scoped, CostGoalOutcomeState.Met, 1000, 700, 3, 3, null),
            scored.FinalVerdicts[0]);
        Assert.Equal(new CostGoalOutcomeResult(1, Launches, CostGoalOutcomeState.Missed, 2000, 1700, 3, 3,
            "whole-gate totals"), scored.FinalVerdicts[1]);
        Assert.Equal(original.FinalVerdicts.Skip(2).ToArray(), scored.FinalVerdicts.Skip(2).ToArray());
        Assert.Equal(original.Filing.Baselines.Skip(2).ToArray(), scored.Filing.Baselines.Skip(2).ToArray());
        Assert.Equal(new[] { 0, 1 }, scored.BackScored.Select(entry => entry.LineIndex).ToArray());
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, scored.EmittedLines.Order().ToArray());
        Assert.Equal(2, ReadVerdictEvents().Length);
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

    private void WriteWindow(DateTimeOffset first, int? launches, int other = 0)
    {
        for (var i = 0; i < 3; i++)
            WriteGate(first.AddMinutes(i), launches, other);
    }

    private void WriteGate(DateTimeOffset time, int? launches, int other = 0)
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

        if (launches is { } count)
            File.WriteAllLines(prefix + ".test-lane.launch-lock-summary.txt", [ClassRecord("C", count), ClassRecord("c", other)]);
    }

    private static string ClassRecord(string name, int count) => FormattableString.Invariant(
        $"LAUNCH_LOCK_BY_CLASS pid=1 class={name} launches={count} create_ms_total=0 by_entry=GitCli:{count}");

    private void WriteOriginalEvent(GoalId goal) =>
        Assert.True(events.AppendRequired(VerdictEvent, goal.Value,
            $"OUTCOME_VERDICT goal={goal} line=1 verdict=insufficient-data reason=baseline-unavailable",
            timestamp: EvaluatedAt.AddMinutes(-1), eventId: $"outcome-verdict:{goal}:0:insufficient-data"));

    private ConductEventRecord[] ReadVerdictEvents() => !File.Exists(events.CurrentPath) ? [] :
        File.ReadLines(events.CurrentPath).Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, Json)!)
            .Where(row => row.EventKind == VerdictEvent).ToArray();

    private string RecordPath(GoalId goal) => Path.Combine(root, "cost-goal-outcomes", $"{goal}.json");

    private void Run()
    {
        sweep.Run(() => EvaluatedAt);
        Assert.Empty(failures);
    }

    private void AssertNoRewrite(GoalId goal)
    {
        var path = RecordPath(goal);
        File.SetLastWriteTimeUtc(path, FiledAt.UtcDateTime);
        var modified = File.GetLastWriteTimeUtc(path);
        var contents = File.ReadAllBytes(path);
        var previousEvents = ReadVerdictEvents();

        Run();

        Assert.Equal(contents, File.ReadAllBytes(path));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
        Assert.Equal(previousEvents, ReadVerdictEvents());
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(root);
}
