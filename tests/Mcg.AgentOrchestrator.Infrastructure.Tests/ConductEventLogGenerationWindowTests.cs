using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its files, clock and file handles.
public sealed class ConductEventLogGenerationWindowTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("conduct-event-window-");
    private string Active => Path.Combine(root.FullName, ConductEventLogWriter.CurrentFileName);

    [Fact]
    public void OneHourWindowOpensOnlyEligibleGenerationsInOrder()
    {
        for (var hours = 14 * 24; hours >= 2; hours -= 2)
        {
            var at = Now.AddHours(-hours);
            WriteGeneration(at, Event(at, "older"));
        }
        var cutoff = Now.AddHours(-1);
        var justOutside = cutoff.AddSeconds(-1);
        WriteGeneration(justOutside, Event(justOutside, "outside"));
        var boundary = WriteGeneration(cutoff, Event(cutoff.AddMinutes(-1), "overlap"), Event(cutoff, "boundary"));
        var newer = WriteGeneration(Now.AddMinutes(-20), Event(Now.AddMinutes(-20), "newer"));
        File.WriteAllLines(Active, [Event(Now, "active")]);
        File.SetLastWriteTimeUtc(Active, justOutside.UtcDateTime);

        var opened = new List<string>();
        var events = ConductEventLogGenerations.OldestFirst(Active, cutoff)
            .SelectMany(path => ConductEventLogGenerations.ReadFileLines(path, opened.Add)).ToArray();

        Assert.Equal(new[] { boundary, newer, Active }, opened);
        Assert.Equal(new[] { cutoff.AddMinutes(-1), cutoff, Now.AddMinutes(-20), Now },
            events.Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, JsonOptions)!.Timestamp));
    }

    [Fact]
    public void GenerationRemovedAfterListingDoesNotHideTheActiveFile()
    {
        var generation = WriteGeneration(Now.AddMinutes(-10), Event(Now.AddMinutes(-10), "rotated"));
        var activeLine = Event(Now, "active");
        File.WriteAllLines(Active, [activeLine]);
        var paths = ConductEventLogGenerations.OldestFirst(Active, Now.AddHours(-1)).ToArray();
        Assert.Equal(new[] { generation, Active }, paths);
        File.Delete(generation);

        Assert.Equal(activeLine, Assert.Single(paths.SelectMany(path => ConductEventLogGenerations.ReadFileLines(path))));
    }

    [Fact]
    public void TwoDayMeasurementIncludesTicksAndAdoptionsBeyondEightGenerations()
    {
        var times = Enumerable.Range(1, 14 * 6).Select(index => Now.AddHours(-4 * index)).Reverse().ToArray();
        var cutoff = Now.AddDays(-2);
        const string landed = "landed-in-old-generation";
        for (var i = 0; i < times.Length; i++)
        {
            var at = times[i];
            var commit = i == 0 || at == cutoff ? landed : $"build-{i}";
            WriteGeneration(at,
                Event(at, $"PHASE_TIMING tick={i} phase=sweep elapsed_ms=20 sweep_steps=owned-root-reap:10:1"),
                Event(at, $"FLEET_BUILD_ADOPTED commit={commit}"));
        }
        var window = times.Where(at => at >= cutoff).ToArray();
        Assert.Equal(12, window.Length);
        Assert.Equal(window, TickStepLedgerReader.Read(Active, cutoff).Select(tick => tick.Timestamp));
        Assert.Equal(window, CostGoalOutcomeSweep.ReadAdoptions(Active, cutoff).Select(adoption => adoption.At));

        var outcomes = new CostGoalOutcomeStore(root.FullName);
        var metric = new OutcomeMetricLine("tick-step-milliseconds:owned-root-reap", "decrease", "20%", 3);
        var baseline = new OutcomeMetricBaseline(metric, 20, 3, null);
        var goal = GoalId.New();
        outcomes.RecordFiling(GoalId.New(), new(Now.AddDays(-13), null, []));
        outcomes.RecordFiling(goal, new(cutoff, null, [baseline]));
        outcomes.RecordFiling(GoalId.New(), new(Now.AddHours(-4), null, [baseline]));
        var failures = new List<string>();
        var sweep = new CostGoalOutcomeSweep(root.FullName, outcomes,
            () => (new BacklogStore(Path.Combine(root.FullName, "backlog.db")), new ConductEventLogWriter(Active)),
            id => id == goal ? landed : null, null, (_, _) => false, failures.Add, conductEventsLogPath: Active);

        sweep.Run(() => Now);

        Assert.Empty(failures);
        var result = Assert.IsType<CostGoalOutcomeRecord>(outcomes.Read(goal));
        Assert.Equal(new CostGoalOutcomeAdoption(landed, landed, cutoff), result.Adoption);
        var verdict = Assert.Single(result.FinalVerdicts);
        Assert.Equal(CostGoalOutcomeState.Met, verdict.State);
        Assert.Equal(10d, verdict.After);
        Assert.Equal(3, verdict.AfterSampleSize);
    }

    [Fact]
    public void RequiredEventLookupStopsAtTheEighthRotatedGeneration()
    {
        const string eighth = "eighth-newest";
        const string ninth = "ninth-newest";
        var paths = Enumerable.Range(0, 30).Select(i => WriteGeneration(Now.AddMinutes(i - 30),
            Event(Now.AddMinutes(i - 30), $"row {i}", i == 22 ? eighth : i == 21 ? ninth : $"id-{i}"))).ToArray();
        var activeLine = Event(Now, "existing active row");
        File.WriteAllLines(Active, [activeLine]);

        var locked = new List<FileStream>();
        try
        {
            // Leave the ninth generation readable so a lookup past the budget would deduplicate it.
            foreach (var path in paths[..^9]) locked.Add(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None));
            Assert.ThrowsAny<IOException>(() => File.ReadAllText(paths[^10]));
            var writer = new ConductEventLogWriter(Active);

            Assert.True(writer.AppendRequired("required", null, "already recorded", eventId: eighth));
            Assert.Equal(activeLine, Assert.Single(File.ReadAllLines(Active)));
            Assert.True(writer.AppendRequired("required", null, "outside deduplication window", eventId: ninth));
            var rows = File.ReadAllLines(Active);
            Assert.Equal(2, rows.Length);
            Assert.Equal(ninth, JsonSerializer.Deserialize<ConductEventRecord>(rows[1], JsonOptions)?.EventId);
        }
        finally
        {
            foreach (var handle in locked) handle.Dispose();
        }
    }

    private static string Event(DateTimeOffset at, string detail, string? eventId = null) =>
        JsonSerializer.Serialize(new ConductEventRecord(at, "test", null, detail, EventId: eventId), JsonOptions);

    private string WriteGeneration(DateTimeOffset at, params string[] lines)
    {
        var path = Path.Combine(root.FullName, $"conduct-events-{at.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}.log");
        File.WriteAllLines(path, lines);
        File.SetLastWriteTimeUtc(path, at.UtcDateTime);
        return path;
    }

    public void Dispose() => root.Delete(recursive: true);
}
