using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using Sample = Mcg.AgentOrchestrator.Infrastructure.AcceptanceClassDurationHistoryStore.Sample;

// Parallel-safe: each test owns its worktree, ledger and lane artifacts.
public sealed class AcceptanceClassLaunchHistoryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("class-launch-history-");
    private string StorePath => AcceptanceClassDurationHistoryStore.ResolveStorePath(_root.FullName);

    [Fact]
    public void RecordAttempt_WithLaunchFields_RoundTrips()
    {
        Record("one", 5, new("one", "Balanced 1", "Fixture.A", 12, Launches: 40, CreateMilliseconds: 1250.5),
            new("one", "Balanced 1", "Fixture.Zero", 1, Launches: 0, CreateMilliseconds: 0));

        using var document = JsonDocument.Parse(File.ReadAllText(StorePath));
        var classes = document.RootElement.GetProperty("classes");
        var sample = Assert.Single(classes.GetProperty("Fixture.A").EnumerateArray());
        Assert.Equal(40m, sample.GetProperty("launches").GetDecimal());
        Assert.Equal(1250.5, sample.GetProperty("createMilliseconds").GetDouble());
        var inputs = AcceptanceClassDurationHistoryStore.ReadModelInputs(_root.FullName, 5, out var failure);
        Assert.Null(failure);
        Assert.Equal(12, inputs["Fixture.A"].Seconds);
        var costs = ReadLaunchCosts(5);
        Assert.Equal(40m, costs.LaunchesFor("Fixture.A"));
        Assert.Equal(1.2505, costs.SerializedLaunchSecondsFor("Fixture.A"), 6);
        Assert.Equal((0m, 0d), costs.ForClass("Fixture.Zero")!.Value);
    }

    [Fact]
    public void Read_LegacyVersionOneStore_ReturnsDurationsAndNoLaunchCosts()
    {
        WriteStore("""
            {"version":1,"classes":{"Fixture.A":[
              {"attemptId":"legacy","lane":"Balanced 1","className":"Fixture.A","seconds":12,"slotCount":2}
            ]}}
            """);

        var inputs = AcceptanceClassDurationHistoryStore.ReadModelInputs(_root.FullName, 5, out var failure);
        Assert.Null(failure);
        Assert.Equal(12, inputs["Fixture.A"].Seconds);
        Assert.Equal(2, inputs["Fixture.A"].SlotCount);
        Assert.True(ReadLaunchCosts(5).IsEmpty);
    }

    [Theory]
    [InlineData(-1, 1d)]
    [InlineData(1, -1d)]
    [InlineData(1, double.NaN)]
    [InlineData(1, double.PositiveInfinity)]
    [InlineData(1, double.NegativeInfinity)]
    public void RecordAttempt_InvalidLaunchValue_RejectsSampleWithoutChangingStore(int launches, double createMilliseconds)
    {
        Record("good", 5, new Sample("good", "Balanced 1", "Fixture.A", 12));
        var before = File.ReadAllText(StorePath);

        Assert.Equal("class-history-invalid-sample", AcceptanceClassDurationHistoryStore.RecordAttempt(_root.FullName,
            "bad", [new("bad", "Balanced 1", "Fixture.A", 12, Launches: launches, CreateMilliseconds: createMilliseconds)],
            5, completed: true, passed: true));
        Assert.Equal(before, File.ReadAllText(StorePath));
    }

    [Theory]
    [InlineData("\"launches\":-1,\"createMilliseconds\":1")]
    [InlineData("\"launches\":\"Infinity\",\"createMilliseconds\":1")]
    [InlineData("\"launches\":1e100,\"createMilliseconds\":1")]
    [InlineData("\"launches\":1,\"createMilliseconds\":-1")]
    [InlineData("\"launches\":1,\"createMilliseconds\":\"NaN\"")]
    [InlineData("\"launches\":1,\"createMilliseconds\":1e400")]
    public void Read_InvalidPersistedLaunchValue_DropsOnlyItsSample(string fields)
    {
        WriteStore($$$"""
            {"version":1,"classes":{"Fixture.A":[
              {"attemptId":"good","lane":"Balanced 1","className":"Fixture.A","seconds":12,"launches":2,"createMilliseconds":500},
              {"attemptId":"bad","lane":"Balanced 1","className":"Fixture.A","seconds":1000,{{{fields}}}}
            ]}}
            """);

        var inputs = AcceptanceClassDurationHistoryStore.ReadModelInputs(_root.FullName, 5, out var failure);
        Assert.Null(failure);
        Assert.Equal(12, inputs["Fixture.A"].Seconds);
        var observation = AcceptanceClassDurationHistoryStore.ReadMedianObservations(_root.FullName, 5, out failure);
        Assert.Null(failure);
        Assert.Equal(new AcceptanceClassDurationHistoryStore.MedianObservation(12, 1), observation["Fixture.A"]);
        Assert.Equal((2m, 500d), ReadLaunchCosts(5).ForClass("Fixture.A")!.Value);
    }

    [Fact]
    public void ReadLaunchCosts_WindowsBeforeFilteringAndComputesIndependentClassMedians()
    {
        Record("old", 20, new Sample("old", "Balanced 1", "Fixture.A", 1, Launches: 999, CreateMilliseconds: 999));
        Record("first", 20, new("first", "Balanced 1", "Fixture.A", 1, Launches: 10, CreateMilliseconds: 900),
            new("first", "Balanced 1", "Fixture.B", 1, Launches: 1, CreateMilliseconds: 500));
        Record("second", 20, new("second", "Balanced 1", "Fixture.A", 1, Launches: 900),
            new("second", "Balanced 1", "Fixture.B", 1, Launches: 2, CreateMilliseconds: 1000),
            new("second", "Balanced 1", "Fixture.Partial", 1, CreateMilliseconds: 75));
        Record("third", 20, new("third", "Balanced 1", "Fixture.A", 1, Launches: 31, CreateMilliseconds: 100),
            new("third", "Balanced 1", "Fixture.B", 1, Launches: 3, CreateMilliseconds: 200),
            new("third", "Balanced 1", "Fixture.Legacy", 1));

        var costs = ReadLaunchCosts(3);
        Assert.Equal((20.5m, 500d), costs.ForClass("Fixture.A")!.Value);
        Assert.Equal((2m, 500d), costs.ForClass("Fixture.B")!.Value);
        Assert.Null(costs.ForClass("Fixture.Partial"));
        Assert.Null(costs.ForClass("Fixture.Legacy"));
    }

    [Fact]
    public void PlanWriter_PassingLane_EnrichesMatchingClassesFromDistinctCompanions()
    {
        var first = WriteTrx("first", "Fixture.A");
        var second = WriteTrx("second", "Fixture.A");
        var unlisted = WriteTrx("unlisted", "Fixture.B");
        WriteSummary(first, "class=Fixture.A launches=10 create_ms_total=100",
            "class=Fixture.SummaryOnly launches=1000 create_ms_total=1000");
        WriteSummary(second, "class=Fixture.A launches=20 create_ms_total=250");

        RecordLane(true, first, second, first, unlisted);

        using var document = JsonDocument.Parse(File.ReadAllText(StorePath));
        var classes = document.RootElement.GetProperty("classes");
        Assert.False(classes.TryGetProperty("Fixture.SummaryOnly", out _));
        var observed = Assert.Single(classes.GetProperty("Fixture.A").EnumerateArray());
        Assert.Equal(30m, observed.GetProperty("launches").GetDecimal());
        Assert.Equal(350, observed.GetProperty("createMilliseconds").GetDouble());
        AssertLaunchFieldsMissing(Assert.Single(classes.GetProperty("Fixture.B").EnumerateArray()));
    }

    [Fact]
    public void PlanWriter_FailedLane_RecordsNoSamples()
    {
        var trx = WriteTrx("failed", "Fixture.A");
        WriteSummary(trx, "class=Fixture.A launches=10 create_ms_total=100");
        Assert.Equal(1, AcceptanceClassDurationResultReader.Read([trx])!["Fixture.A"]);

        RecordLane(false, trx);

        Assert.False(File.Exists(StorePath));
    }

    [Fact]
    public void PlanWriter_MissingCompanion_RecordsDurationWithUnknownLaunchFields()
    {
        RecordLane(true, WriteTrx("seconds-only", "Fixture.A"));

        using var document = JsonDocument.Parse(File.ReadAllText(StorePath));
        var sample = Assert.Single(document.RootElement.GetProperty("classes").GetProperty("Fixture.A").EnumerateArray());
        Assert.Equal(1, sample.GetProperty("seconds").GetDouble());
        AssertLaunchFieldsMissing(sample);
    }

    [Fact]
    public void ResolveExecution_LaunchBoundSeparatesEqualDurationClasses()
    {
        var settings = SeedBalancedFixture(withLaunches: true);
        var legacy = PackSecondsOnly(settings);
        Assert.Same(LaneFor(legacy, "Fixture.H"), LaneFor(legacy, "Fixture.L"));

        var layout = ResolveLayout(settings);

        Assert.NotSame(LaneFor(layout, "Fixture.H"), LaneFor(layout, "Fixture.L"));
        Assert.Equal(legacy.Lanes.Max(lane => lane.PredictedWallSeconds),
            layout.Lanes.Max(lane => lane.PredictedWallSeconds));
    }

    [Fact]
    public void ResolveExecution_WithoutLaunchHistory_MatchesSecondsOnlyPlan()
    {
        var settings = SeedBalancedFixture(withLaunches: false);
        var legacy = PackSecondsOnly(settings);
        Assert.Equal(3, legacy.Lanes.Count);

        Assert.Equal(JsonSerializer.Serialize(legacy.Lanes), JsonSerializer.Serialize(ResolveLayout(settings).Lanes));
    }

    private AcceptanceGateEngineSettings SeedBalancedFixture(bool withLaunches)
    {
        const string manifest = """
            {"version":1,"checks":[],"engine":{
              "laneTestSourceRoots":["tests/Mcg.AgentOrchestrator.Infrastructure.Tests"],
              "infrastructureTestLanes":[],
              "balancedLanePool":{"laneCount":3,"historyWindow":5}
            }}
            """;
        var config = _root.CreateSubdirectory("config");
        File.WriteAllText(Path.Combine(config.FullName, "acceptance-manifest.json"), manifest);
        var source = _root.CreateSubdirectory("tests/Mcg.AgentOrchestrator.Infrastructure.Tests");
        foreach (var name in new[] { "F", "H", "I", "L" })
            File.WriteAllText(Path.Combine(source.FullName, name + ".cs"),
                $"namespace Fixture; public class {name} {{ [Xunit.Fact] public void Executes() {{ }} }}");
        Record("seed", 5, new("seed", "Balanced 1", "Fixture.F", 300), new("seed", "Balanced 2", "Fixture.I", 100),
            new("seed", "Balanced 3", "Fixture.H", 100, Launches: withLaunches ? 1000 : null,
                CreateMilliseconds: withLaunches ? 3000 : null),
            new("seed", "Balanced 3", "Fixture.L", 100, Launches: withLaunches ? 100 : null,
                CreateMilliseconds: withLaunches ? 1000 : null));
        return AcceptanceGateEngineSettings.Load(_root.FullName);
    }

    private AcceptanceBalancedLaneLayout PackSecondsOnly(AcceptanceGateEngineSettings settings)
    {
        var pool = settings.BalancedLanePool!;
        var census = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, _root.FullName);
        Assert.Equal(["Fixture.F", "Fixture.H", "Fixture.I", "Fixture.L"], census.Select(item => item.FullName));
        var inputs = AcceptanceClassDurationHistoryStore.ReadModelInputs(_root.FullName, pool.HistoryWindow, out var failure);
        Assert.Null(failure);
        Assert.Equal(4, inputs.Count);
        Assert.Equal(inputs["Fixture.H"].Seconds, inputs["Fixture.L"].Seconds);
        return AcceptanceBalancedLanePacker.Pack(census,
            inputs.ToDictionary(pair => pair.Key, pair => pair.Value.Seconds, StringComparer.Ordinal), pool, inputs);
    }

    private AcceptanceBalancedLaneLayout ResolveLayout(AcceptanceGateEngineSettings settings)
    {
        var layout = Assert.IsType<AcceptanceBalancedLaneLayout>(
            AcceptanceInfrastructureLaneResolver.ResolveExecution(settings, _root.FullName).Layout);
        Assert.Null(layout.HistoryReadFailure);
        return layout;
    }

    private static AcceptanceBalancedLanePrediction LaneFor(AcceptanceBalancedLaneLayout layout, string className) =>
        Assert.Single(layout.Lanes, lane => lane.Members.Contains(className));

    private void RecordLane(bool passed, params string[] paths)
    {
        const string lane = "Balanced 1";
        var layout = AcceptanceBalancedLanePacker.Pack([new("Fixture.A", null)], new Dictionary<string, double>(),
            new() { LaneCount = 1 });
        var writer = AcceptanceBalancedLanePlanWriter.Publish(new(AcceptanceGateLanePlan.CurrentSchemaVersion,
            "attempt", [lane], []), null, null, _ => { }, TimeProvider.System, _root.FullName, layout);
        var check = new Check
        {
            Name = "infrastructure tests: " + lane,
            Project = AcceptancePolicyShardPlanner.InfrastructureTestsProject
        };
        writer.Record(check, new(check.Name, passed, 0, null, TestResultPaths: paths));
        writer.Complete("completed");
        Assert.Null(writer.Snapshot.BalancedLayout!.HistoryWriteFailure);
    }

    private string WriteTrx(string name, string className)
    {
        var path = Path.Combine(_root.FullName, name + ".trx");
        File.WriteAllText(path, $"""
            <TestRun><TestDefinitions><UnitTest id="{className}"><TestMethod className="{className}" name="Example" /></UnitTest></TestDefinitions>
            <Results><UnitTestResult testId="{className}" outcome="Passed" duration="00:00:01" /></Results>
            <ResultSummary outcome="Completed"><Counters total="1" executed="1" notExecuted="0" /></ResultSummary>
            </TestRun>
            """);
        return path;
    }

    private static void WriteSummary(string trx, params string[] rows) =>
        File.WriteAllLines(Path.ChangeExtension(trx, ".launch-lock-summary.txt"),
            rows.Select(row => "LAUNCH_LOCK_BY_CLASS " + row));

    private static void AssertLaunchFieldsMissing(JsonElement sample)
    {
        Assert.Equal(JsonValueKind.Null, sample.GetProperty("launches").ValueKind);
        Assert.Equal(JsonValueKind.Null, sample.GetProperty("createMilliseconds").ValueKind);
    }

    private void Record(string attempt, int window, params Sample[] samples) =>
        Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(_root.FullName, attempt, samples,
            window, completed: true, passed: true));

    private AcceptanceClassLaunchCosts ReadLaunchCosts(int window)
    {
        var costs = AcceptanceClassDurationHistoryStore.ReadLaunchCosts(_root.FullName, window, out var failure);
        Assert.Null(failure);
        return costs;
    }

    private void WriteStore(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        File.WriteAllText(StorePath, content);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
