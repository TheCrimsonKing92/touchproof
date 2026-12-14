using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each test owns its fixture directory and captures its own output.
public sealed class GateStatsLanePredictionTests : CliTaskQueryTestSupport, IDisposable
{
    private const string Goal = "a123bcde123456789012345678901234";
    private const string Older = "a123bcde-0-20261209120000000";
    private const string Newer = "a123bcde-0-20261209130000000-12345678901234567890123456789012";
    private const string Latest = "a123bcde-0-20261209140000000-12345678901234567890123456789012";
    private readonly string _root = CreateTempDirectory();

    [Fact]
    public void TwoGates_MissingReceipt_PrintsValuesAndListsMissingLane()
    {
        WritePlan(Newer, Lane("Balanced 2", 80, "Fixture.B"), Lane("Balanced 1", 100, "Fixture.A"));
        WritePlan(Older, Lane("Balanced 1", 110, "Fixture.C"), Lane("Balanced 2", 90, "Fixture.D"));
        Receipt("tests: Balanced 1", 150_000, "2026-12-09T13:20:00Z", Newer);
        Receipt("tests: Balanced 1", 180_000, "2026-12-09T13:25:00Z", run: 1);
        Receipt("Balanced 1", 0, "2026-12-09T12:20:00Z");
        Receipt("Balanced 2", 45_000, "2026-12-09T12:30:00Z");
        Receipt("Balanced 2", 62_000, "2026-12-09T13:30:00Z", Older, goal: "other-goal");

        Assert.Equal(new[]
        {
            $"gate={Newer}\tlane=Balanced 1\tpredicted_wall_seconds=100\tactual_wall_seconds=150\tratio=1.5\tlargest_unit=Fixture.A\tlargest_unit_kind=class\tlargest_unit_seconds=100\trerun_wall_seconds=1:180",
            $"gate={Newer}\tlane=Balanced 2\tpredicted_wall_seconds=80\tactual_wall_seconds=-\tratio=n/a\tlargest_unit=Fixture.B\tlargest_unit_kind=class\tlargest_unit_seconds=80",
            $"gate={Newer}\tmax_predicted_lane=Balanced 1\tmax_predicted_wall_seconds=100\tmax_actual_lane=Balanced 1\tmax_actual_wall_seconds=150\tmax_actual_incomplete=true",
            $"gate={Newer}\tdiagnostic=lane-receipt-missing\tlane=Balanced 2",
            $"gate={Older}\tlane=Balanced 1\tpredicted_wall_seconds=110\tactual_wall_seconds=0\tratio=0\tlargest_unit=Fixture.C\tlargest_unit_kind=class\tlargest_unit_seconds=110",
            $"gate={Older}\tlane=Balanced 2\tpredicted_wall_seconds=90\tactual_wall_seconds=45\tratio=0.5\tlargest_unit=Fixture.D\tlargest_unit_kind=class\tlargest_unit_seconds=90",
            $"gate={Older}\tmax_predicted_lane=Balanced 1\tmax_predicted_wall_seconds=110\tmax_actual_lane=Balanced 2\tmax_actual_wall_seconds=45\tmax_actual_incomplete=false"
        }, Report("--last", "2").Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));

        using var json = JsonDocument.Parse(Report("--last", "2", "--json"));
        Assert.Equal(2, json.RootElement.GetArrayLength());
        var gate = json.RootElement[0];
        Assert.Equal(Newer, gate.GetProperty("gate").GetString());
        var lanes = gate.GetProperty("lanes");
        Assert.Equal(150, lanes[0].GetProperty("actualWallSeconds").GetDouble());
        Assert.Equal(1.5, lanes[0].GetProperty("ratio").GetDouble());
        Assert.Equal(180, lanes[0].GetProperty("reruns")[0].GetProperty("wallSeconds").GetDouble());
        Assert.Equal(JsonValueKind.Null, lanes[1].GetProperty("ratio").ValueKind);
        Assert.Equal("lane-receipt-missing", gate.GetProperty("diagnostics")[0].GetProperty("reason").GetString());
        Assert.True(gate.GetProperty("maxActualIncomplete").GetBoolean());
    }

    [Fact]
    public void SelectedExecution_ReportsSkippedExecutedAndMissingLanes()
    {
        WritePlan(Newer, ["Balanced 2", "Balanced selected 1", "Balanced selected 2", "Residual", "Process spawning 1"],
            [new("Balanced 1", AcceptanceGateLaneSkip.LaneNotSelected)],
            new("Enforce", "selected", null, null, [], [], [], [], 1, 1, 1, 1, 0, false, Applied: true)
            { SelectedLanePredictions = [new("Balanced selected 1", 60)] },
            Lane("Balanced 1", 100, "Fixture.A"), Lane("Balanced 2", 80, "Fixture.B"));
        Receipt("infrastructure tests: Balanced 1", 55_000, "2026-12-09T13:15:00Z", Newer);
        Receipt("infrastructure tests: Balanced selected 1", 72_000, "2026-12-09T13:20:00Z", Newer);
        Receipt("infrastructure tests: Balanced selected 1", 90_000, "2026-12-09T13:25:00Z", run: 1);
        Receipt("infrastructure tests: Balanced selected 2", 48_000, "2026-12-09T13:20:00Z", Newer);
        Receipt("infrastructure tests: Residual", 200_000, "2026-12-09T13:20:00Z", Newer);
        Receipt("infrastructure tests: Process spawning 1", 300_000, "2026-12-09T13:20:00Z", Newer);

        WritePlan(Older, Lane("Balanced 1", 100, "Fixture.A"), Lane("Balanced 2", 80, "Fixture.B"));
        Receipt("infrastructure tests: Balanced 1", 120_000, "2026-12-09T12:15:00Z", Older);
        Receipt("infrastructure tests: Balanced 2", 40_000, "2026-12-09T12:20:00Z", Older);

        var report = Report("--last", "2");
        Assert.Contains($"gate={Newer}\tlane=Balanced 1\tpredicted_wall_seconds=100\tactual_wall_seconds=-\t", report);
        Assert.Contains($"gate={Newer}\tdiagnostic=lane-not-executed\tlane=Balanced 1\treason=selected-execution-lane-not-selected", report);
        Assert.DoesNotContain($"gate={Newer}\tdiagnostic=lane-receipt-missing\tlane=Balanced 1", report);
        Assert.Contains($"gate={Newer}\tlane=Balanced selected 1\tpredicted_wall_seconds=60\tactual_wall_seconds=72\tratio=1.2\t", report);
        Assert.DoesNotContain($"gate={Newer}\tdiagnostic=no-prediction-for-executed-lane\tlane=Balanced selected 1", report);
        Assert.Contains($"gate={Newer}\tlane=Balanced selected 2\tpredicted_wall_seconds=-\tactual_wall_seconds=48\tratio=n/a\t", report);
        Assert.Contains($"gate={Newer}\tdiagnostic=no-prediction-for-executed-lane\tlane=Balanced selected 2", report);
        Assert.Contains($"gate={Newer}\tlane=Balanced 2\tpredicted_wall_seconds=80\tactual_wall_seconds=-\t", report);
        Assert.Contains($"gate={Newer}\tdiagnostic=lane-receipt-missing\tlane=Balanced 2", report);
        Assert.DoesNotContain("\tlane=Residual", report);
        Assert.DoesNotContain("\tlane=Process spawning 1", report);
        Assert.Contains("\tmax_actual_lane=Balanced selected 1\tmax_actual_wall_seconds=72\tmax_actual_incomplete=true", report);
        Assert.Contains($"gate={Older}\tlane=Balanced 1\tpredicted_wall_seconds=100\tactual_wall_seconds=120\tratio=1.2\t", report);
        Assert.Contains($"gate={Older}\tlane=Balanced 2\tpredicted_wall_seconds=80\tactual_wall_seconds=40\tratio=0.5\t", report);

        using var json = JsonDocument.Parse(Report("--last", "2", "--json"));
        var selected = json.RootElement[0];
        var lanes = selected.GetProperty("lanes");
        Assert.Equal(4, lanes.GetArrayLength());
        var executed = lanes[2];
        Assert.Equal("Balanced selected 1", executed.GetProperty("lane").GetString());
        Assert.Equal(60, executed.GetProperty("predictedWallSeconds").GetDouble());
        Assert.Equal(72, executed.GetProperty("actualWallSeconds").GetDouble());
        Assert.Equal(1.2, executed.GetProperty("ratio").GetDouble());
        Assert.Equal(90, executed.GetProperty("reruns")[0].GetProperty("wallSeconds").GetDouble());
        var skipped = selected.GetProperty("diagnostics")[0];
        Assert.Equal("lane-not-executed", skipped.GetProperty("reason").GetString());
        Assert.Equal("selected-execution-lane-not-selected", skipped.GetProperty("skipReason").GetString());
    }

    [Fact]
    public void SelectedLanePrediction_AttainsMaxPredictedAndMaxActual()
    {
        WritePlan(Newer, ["Balanced 1", "Balanced 2", "Balanced selected 1"], [],
            new("Enforce", "selected", null, null, [], [], [], [], 3, 0, 3, 0, 0, false, Applied: true)
            { SelectedLanePredictions = [new("Balanced selected 1", 200)] },
            Lane("Balanced 1", 100, "Fixture.A"), Lane("Balanced 2", 80, "Fixture.B"));
        Receipt("infrastructure tests: Balanced 1", 110_000, "2026-12-09T13:15:00Z", Newer);
        Receipt("infrastructure tests: Balanced 2", 70_000, "2026-12-09T13:15:00Z", Newer);
        Receipt("infrastructure tests: Balanced selected 1", 250_000, "2026-12-09T13:20:00Z", Newer);

        Assert.Contains($"gate={Newer}\tmax_predicted_lane=Balanced selected 1\tmax_predicted_wall_seconds=200" +
            "\tmax_actual_lane=Balanced selected 1\tmax_actual_wall_seconds=250\tmax_actual_incomplete=false", Report());
    }

    [Fact]
    public void LargestUnit_CollectionSumExceedsClasses_NamesCollection()
    {
        WritePackedPlan("Serial");
        Assert.Contains("\tlargest_unit=Serial\tlargest_unit_kind=collection\tlargest_unit_seconds=200", Report());
    }

    [Fact]
    public void LargestUnit_CollectionMembershipRemoved_NamesSingleClass()
    {
        WritePackedPlan(null);
        Assert.Contains("\tlargest_unit=Fixture.C\tlargest_unit_kind=class\tlargest_unit_seconds=150", Report());
    }

    [Fact]
    public void Last_IdentifiesAttemptsWithoutPlansAndKeepsEligibleGate()
    {
        WritePlan(Newer, Lane("Balanced 1", 100, "Fixture.A"), Lane("Balanced 2", 100, "Fixture.B"));
        File.WriteAllText(Path.Combine(AttemptDirectory, Latest + ".result.json"), "{}");
        const string MetadataOnly = "a123bcde-0-20261209150000000-12345678901234567890123456789012";
        File.WriteAllText(Path.Combine(AttemptDirectory, MetadataOnly + ".attempt.json"), "{}");
        File.WriteAllText(Path.Combine(AttemptDirectory, Older + ".result.json"), "{}");
        Receipt("Balanced 1", 40_000, "2026-12-09T13:10:00Z");
        Receipt("Balanced 1", null, "2026-12-09T13:11:00Z", Newer);
        Receipt("Balanced 2", 60_000, "2026-12-09T14:00:00Z"); // At the next attempt's start.
        Receipt("Balanced 2", 70_000, "2026-12-09T13:30:00Z", Older); // Explicit identity takes precedence.
        Receipt("Balanced 2", 80_000, "2026-12-09T13:00:00Z"); // At this attempt's start.

        var report = Report("--last", "1");
        var lines = report.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal($"gate={MetadataOnly}\tdiagnostic=attempt-without-lane-plan", lines[0]);
        Assert.Equal($"gate={Latest}\tdiagnostic=attempt-without-lane-plan", lines[1]);
        Assert.StartsWith($"gate={Newer}\tlane=Balanced 1", lines[2]);
        Assert.DoesNotContain($"gate={Older}", report);
        Assert.Contains($"gate={Newer}\tdiagnostic=lane-receipt-ambiguous\tlane=Balanced 1\tcount=2", report);
        Assert.Contains($"gate={Newer}\tdiagnostic=lane-receipt-missing\tlane=Balanced 2", report);
        Assert.Contains("\tmax_predicted_lane=Balanced 1,Balanced 2\tmax_predicted_wall_seconds=100\tmax_actual_lane=-", report);

        using var json = JsonDocument.Parse(Report("--last", "1", "--json"));
        var reports = json.RootElement;
        Assert.Equal(3, reports.GetArrayLength());
        Assert.Equal(Newer, reports[2].GetProperty("gate").GetString());
        foreach (var (index, attempt) in new[] { (0, MetadataOnly), (1, Latest) })
        {
            Assert.Equal(attempt, reports[index].GetProperty("gate").GetString());
            Assert.Equal(Goal, reports[index].GetProperty("goalId").GetString());
            Assert.Equal(0, reports[index].GetProperty("lanes").GetArrayLength());
            var missing = Assert.Single(reports[index].GetProperty("diagnostics").EnumerateArray());
            Assert.Equal("attempt-without-lane-plan", missing.GetProperty("reason").GetString());
        }
    }

    [Fact]
    public void View_IsReadOnly_LeavesFixtureFilesUnchanged()
    {
        WritePlan(Newer, new AcceptanceBalancedLanePrediction("Balanced 1", 0, ["Fixture.Legacy"]));
        Receipt("Balanced 1", 32_000, "2026-12-09T13:20:00Z", Newer);
        var before = Snapshot();
        var report = Report();
        Assert.Contains("actual_wall_seconds=32\tratio=n/a\tlargest_unit=unrecorded\tlargest_unit_kind=unrecorded", report);
        Assert.Contains("diagnostic=predicted-wall-zero\tlane=Balanced 1", report);
        Assert.Contains("diagnostic=largest-unit-unrecorded\tlane=Balanced 1", report);
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("--last", "0")]
    [InlineData("--last", "--json")]
    [InlineData("--json", "--json")]
    public void View_InvalidArguments_UsesGateStatsUsage(string flag, string value)
    {
        var error = Assert.Throws<ArgumentException>(() => Report(flag, value));
        Assert.Equal(CliCommandHelp.GateStatsUsage, error.Message);
    }

    [Fact]
    public void Query_MissingAttemptsRoot_RoutesToPredictionView()
    {
        string[] args = ["gate-stats", "lane-prediction", "--last", "1", "--json"];
        CliCommandHelp.ThrowIfInvalidFlags(args);
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var report = CaptureConsole(() => CliGateStatsQueryCommand.Execute(args, workspace));
        using var json = JsonDocument.Parse(report);
        var diagnostic = Assert.Single(json.RootElement.EnumerateArray()).GetProperty("diagnostics")[0];
        Assert.Equal("no-eligible-gates", diagnostic.GetProperty("reason").GetString());
    }

    private string AttemptDirectory => Path.Combine(_root, AcceptanceGateOutcomeLedger.AttemptRoot, Goal);
    private string ReceiptPath => Path.Combine(_root, GateLaneReceiptLedger.FileName);

    private static AcceptanceBalancedLanePrediction Lane(string lane, double seconds, string testClass) =>
        new(lane, seconds, [testClass])
        {
            PredictedWallSeconds = seconds,
            Units = [new(testClass, "class", [testClass], seconds, seconds)]
        };

    private void WritePackedPlan(string? collection)
    {
        AcceptanceTestClassDescriptor[] classes = [new("Fixture.A", collection), new("Fixture.B", collection), new("Fixture.C", null)];
        var costs = new Dictionary<string, double> { ["Fixture.A"] = 100, ["Fixture.B"] = 100, ["Fixture.C"] = 150 };
        var layout = AcceptanceBalancedLanePacker.Pack(classes, costs, new() { LaneCount = 1 });
        WritePlan(Newer, layout.Lanes.ToArray());
    }

    private void WritePlan(string id, params AcceptanceBalancedLanePrediction[] lanes) =>
        WritePlan(id, lanes.Select(lane => lane.Name).ToArray(), [], null, lanes);

    private void WritePlan(string id, string[] scheduled, AcceptanceGateLaneSkip[] skipped,
        AcceptanceSelectedExecutionRecord? selected, params AcceptanceBalancedLanePrediction[] lanes)
    {
        Directory.CreateDirectory(AttemptDirectory);
        var plan = new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, id, scheduled, skipped,
            new(10, 30, lanes, "Residual", [])) { SelectedExecution = selected };
        File.WriteAllText(Path.Combine(AttemptDirectory, id + AcceptanceGateLanePlan.ArtifactSuffix), plan.ToJson());
    }

    private void Receipt(string lane, double? wall, string at, string? attempt = null, int run = 0, string goal = Goal)
    {
        var receipt = new Dictionary<string, object?>
        {
            ["goal_id"] = goal, ["lane"] = lane, ["wall_ms"] = wall, ["recorded_at"] = at, ["run_ordinal"] = run
        };
        if (attempt is not null) receipt["attempt_id"] = attempt;
        File.AppendAllText(ReceiptPath, JsonSerializer.Serialize(receipt) + Environment.NewLine);
    }

    private string Report(params string[] flags)
    {
        using var output = new StringWriter();
        CliGateStatsLanePredictionCommand.Execute(["gate-stats", "lane-prediction", .. flags], _root, ReceiptPath, output);
        return output.ToString();
    }

    private (string Path, long Length, DateTime LastWrite, string Hash)[] Snapshot() =>
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => (path, new FileInfo(path).Length, File.GetLastWriteTimeUtc(path),
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))).ToArray();

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
