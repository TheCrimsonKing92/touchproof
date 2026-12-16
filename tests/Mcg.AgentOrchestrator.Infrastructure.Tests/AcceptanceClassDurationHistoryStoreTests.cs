using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

// Parallel-safe: uniquely owned temporary store, no global route overrides.
public sealed class AcceptanceClassDurationHistoryStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "class-history-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void MissingStore_ReturnsNoHistory_WithoutAReadFailure()
    {
        Assert.Empty(AcceptanceClassDurationHistoryStore.ReadMedians(_root, 5, out var reason));
        Assert.Null(reason);
    }

    [Theory]
    [InlineData("{broken", "JsonException")]
    [InlineData("{\"version\":99,\"classes\":{}}", "InvalidDataException")]
    public void CorruptStore_ReportsReadAndWriteFailures_AndPreservesData(string text, string error)
    {
        var path = AcceptanceClassDurationHistoryStore.ResolveStorePath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        Assert.Empty(AcceptanceClassDurationHistoryStore.ReadMedians(_root, 5, out var reason));
        Assert.Equal("class-history-read:" + error, reason);
        Assert.Equal("class-history-write:" + error, AcceptanceClassDurationHistoryStore.RecordAttempt(
            _root, "attempt", [new("attempt", "Balanced 1", "Tests.A", 1)], 5, true, true));
        Assert.Equal(text, File.ReadAllText(path));
    }

    [Fact]
    public void UnreadableStore_ReportsReadFailure_InsteadOfMissingHistory()
    {
        Directory.CreateDirectory(AcceptanceClassDurationHistoryStore.ResolveStorePath(_root));
        Assert.Empty(AcceptanceClassDurationHistoryStore.ReadMedians(_root, 5, out var reason));
        Assert.StartsWith("class-history-read:", reason);
    }

    [Fact]
    public void CompletedAttempts_KeepBoundedMedians_AndIgnoreFailedOrIncomplete()
    {
        Record("first", 10, 20);
        Record("second", 30, 40);
        Assert.Equal(20, AcceptanceClassDurationHistoryStore.ReadMedians(_root, 2)["Tests.A"]);
        Assert.Equal(30, AcceptanceClassDurationHistoryStore.ReadMedians(_root, 2)["Tests.B"]);
        var packed = AcceptanceBalancedLanePacker.Pack([new("Tests.A", null), new("Tests.B", null)],
            AcceptanceClassDurationHistoryStore.ReadMedians(_root, 2), new() { LaneCount = 1 });
        Assert.Equal(50, Assert.Single(packed.Lanes).PredictedSeconds);
        var original = File.ReadAllText(AcceptanceClassDurationHistoryStore.ResolveStorePath(_root));
        Record("failed", 999, 999, passed: false);
        Record("incomplete", 999, 999, completed: false);
        Record("second", 999, 999);
        Assert.Equal(original, File.ReadAllText(AcceptanceClassDurationHistoryStore.ResolveStorePath(_root)));
        Record("third", 50, 60);
        Assert.Equal(40, AcceptanceClassDurationHistoryStore.ReadMedians(_root, 2)["Tests.A"]);
        using var document = JsonDocument.Parse(File.ReadAllText(AcceptanceClassDurationHistoryStore.ResolveStorePath(_root)));
        Assert.Equal(["second", "third"], document.RootElement.GetProperty("classes").GetProperty("Tests.A")
            .EnumerateArray().Select(row => row.GetProperty("attemptId").GetString()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ConcurrentLaneCount_RoundTrips_LegacySampleReadsNull_AndNonPositiveIsRejected(int invalidCount)
    {
        const int window = 20;
        var path = AcceptanceClassDurationHistoryStore.ResolveStorePath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {"version":1,"classes":{"Tests.A":[{"attemptId":"legacy","lane":"Balanced 1","className":"Tests.A","seconds":1}]}}
            """);

        var sample = new AcceptanceClassDurationHistoryStore.Sample("current", "Balanced 1", "Tests.A", 2,
            ConcurrentLaneCount: 7);
        Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(_root, sample.AttemptId, [sample], window, true, true));

        var stored = File.ReadAllBytes(path);
        using var document = JsonDocument.Parse(stored);
        Assert.Equal(1, document.RootElement.GetProperty("version").GetInt32());
        Assert.Collection(document.RootElement.GetProperty("classes").GetProperty("Tests.A").EnumerateArray(),
            legacy => Assert.Equal(JsonValueKind.Null, legacy.GetProperty("concurrentLaneCount").ValueKind),
            current => Assert.Equal(7, current.GetProperty("concurrentLaneCount").GetInt32()));
        Assert.Equal(2, AcceptanceClassDurationHistoryStore.ReadModelInputs(_root, window, out var reason)["Tests.A"].Seconds);
        Assert.Null(reason);

        var invalid = sample with { AttemptId = "invalid", ConcurrentLaneCount = invalidCount };
        Assert.Equal("class-history-invalid-sample",
            AcceptanceClassDurationHistoryStore.RecordAttempt(_root, invalid.AttemptId, [invalid], window, true, true));
        Assert.Equal(stored, File.ReadAllBytes(path));

        File.WriteAllText(path, FormattableString.Invariant($$"""
            {"version":1,"classes":{"Tests.A":[
                {"attemptId":"invalid","lane":"Balanced 1","className":"Tests.A","seconds":2,"concurrentLaneCount":{{invalidCount}}}
            ]}
            }
            """));
        Assert.Empty(AcceptanceClassDurationHistoryStore.ReadModelInputs(_root, window, out reason));
        Assert.Equal("class-history-read:InvalidDataException", reason);
    }

    [Fact]
    public void TwentySampleWindow_KeepsLatestTwentyOfTwentyFive_AndP75UsesThem()
    {
        var window = new AcceptanceBalancedLanePoolSettings().HistoryWindow;
        foreach (var seconds in Enumerable.Range(1, 25))
        {
            var attempt = FormattableString.Invariant($"a{seconds:D2}");
            Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(_root, attempt,
                [new(attempt, "Balanced 1", "Tests.A", seconds)], window, true, true));
        }

        using var document = JsonDocument.Parse(File.ReadAllText(AcceptanceClassDurationHistoryStore.ResolveStorePath(_root)));
        var rows = document.RootElement.GetProperty("classes").GetProperty("Tests.A");
        Assert.Equal(Enumerable.Range(6, 20).Select(seconds => FormattableString.Invariant($"a{seconds:D2}")),
            rows.EnumerateArray().Select(row => row.GetProperty("attemptId").GetString()));
        var inputs = AcceptanceClassDurationHistoryStore.ReadModelInputs(_root, window, out var reason);
        Assert.Null(reason);
        Assert.Equal(20, inputs["Tests.A"].Seconds);
    }

    [Fact]
    public void ManifestAndDefaultWindowAreTwenty_AndPlanWriterStampsScheduledLaneCount()
    {
        var settings = new AcceptanceBalancedLanePoolSettings { LaneCount = 2 };
        Assert.Equal(20, settings.HistoryWindow);
        var manifest = AcceptanceGateEngineSettings.Load(InfrastructureTestSupport.FindRepositoryRoot());
        Assert.Equal(20, Assert.IsType<AcceptanceBalancedLanePoolSettings>(manifest.BalancedLanePool).HistoryWindow);

        var layout = AcceptanceBalancedLanePacker.Pack([new("Tests.A", null), new("Tests.B", null)],
            new Dictionary<string, double>(), settings);
        Directory.CreateDirectory(_root);
        var firstTrx = WritePassingTrx("Tests.A");
        var secondTrx = WritePassingTrx("Tests.B");
        string[] scheduled = ["Balanced 1", "Balanced 2", "core tests"];
        CompleteAttempt("scheduled", scheduled,
            ("infrastructure tests: Balanced 1", [firstTrx]), ("infrastructure tests: Balanced 2", [secondTrx]));
        CompleteAttempt("unsharded", [], ("infrastructure tests", [firstTrx, secondTrx]));

        using var document = JsonDocument.Parse(File.ReadAllText(AcceptanceClassDurationHistoryStore.ResolveStorePath(_root)));
        var classes = document.RootElement.GetProperty("classes");
        Assert.Equal(["Tests.A", "Tests.B"], classes.EnumerateObject().Select(item => item.Name).Order());
        Assert.All(classes.EnumerateObject(), item => Assert.Collection(item.Value.EnumerateArray(),
            row =>
            {
                Assert.Equal("scheduled", row.GetProperty("attemptId").GetString());
                Assert.Equal(scheduled.Length, row.GetProperty("concurrentLaneCount").GetInt32());
            },
            row =>
            {
                Assert.Equal("unsharded", row.GetProperty("attemptId").GetString());
                Assert.Equal(JsonValueKind.Null, row.GetProperty("concurrentLaneCount").ValueKind);
            }));

        void CompleteAttempt(string attemptId, string[] lanes, params (string Name, string[] Paths)[] checks)
        {
            var writer = AcceptanceBalancedLanePlanWriter.Publish(new(AcceptanceGateLanePlan.CurrentSchemaVersion,
                attemptId, lanes, []), Path.Combine(_root, attemptId), null, _ => { }, TimeProvider.System, _root, layout);
            foreach (var (name, paths) in checks)
            {
                var check = new Check { Name = name, Project = AcceptancePolicyShardPlanner.InfrastructureTestsProject };
                writer.Record(check, new(name, true, 0, null, TestResultPaths: paths));
            }
            writer.Complete("completed");
            Assert.Null(writer.Snapshot.BalancedLayout!.HistoryWriteFailure);
        }
    }

    [Fact]
    public void TrxReader_SumsEveryMethod_IncludingSubsecondDurations()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "complete.trx");
        File.WriteAllText(path, """
            <TestRun><TestDefinitions>
              <UnitTest id="a"><TestMethod className="Tests.A" name="First" /></UnitTest>
              <UnitTest id="b"><TestMethod className="Tests.A" name="Second" /></UnitTest>
            </TestDefinitions><Results>
              <UnitTestResult testId="a" outcome="Passed" duration="00:00:00.100" />
              <UnitTestResult testId="b" outcome="Passed" duration="00:00:00.200" />
            </Results><ResultSummary outcome="Completed"><Counters total="2" executed="2" notExecuted="0" /></ResultSummary></TestRun>
            """);
        Assert.Equal(0.3, AcceptanceClassDurationResultReader.Read([path])!["Tests.A"], 6);
        File.WriteAllText(path, File.ReadAllText(path).Replace("executed=\"2\"", "executed=\"1\""));
        Assert.Null(AcceptanceClassDurationResultReader.Read([path]));
    }

    private string WritePassingTrx(string className)
    {
        var path = Path.Combine(_root, className + ".trx");
        File.WriteAllText(path, $"""
            <TestRun><TestDefinitions><UnitTest id="{className}"><TestMethod className="{className}" name="Example" /></UnitTest></TestDefinitions>
            <Results><UnitTestResult testId="{className}" outcome="Passed" duration="00:00:01" /></Results>
            <ResultSummary outcome="Completed"><Counters total="1" executed="1" notExecuted="0" /></ResultSummary></TestRun>
            """);
        return path;
    }

    private void Record(string attempt, double first, double second, bool completed = true, bool passed = true) =>
        Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(_root, attempt,
            [new(attempt, "Balanced 1", "Tests.A", first), new(attempt, "Balanced 2", "Tests.B", second)],
            2, completed, passed));

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}
