using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Replay = Mcg.AgentOrchestrator.Infrastructure.PriorFailureOrderReplay;

// Parallel-safe: each fixture owns its history and captures output through an async-local writer.
public sealed class GateStatsPriorFailureReplayTests : CliTaskQueryTestSupport, IDisposable
{
    private const string Goal = "a123bcde123456789012345678901234";
    private static readonly DateTimeOffset Now = new(2001, 1, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = CreateTempDirectory();
    private OrchestratorWorkspace Workspace => OrchestratorWorkspace.ForDirectory(_root);

    [Fact]
    public void PriorFailureOrderReplay_FailedAttempt_PriorFailureLaneRecordedLast_ReachesVerdictSoonerWithLessCpu()
    {
        var replay = Replay.Replay([Lane("Slow1", 300, 600), Lane("Slow2", 300, 600), Lane("P", 50, 100)],
            2, ["P"], ["P"]);

        // The slow lanes finish together at 300ms, then P runs to 350ms. CPU totals 600 + 600 + 100.
        Assert.Equal(new Replay.Cost(350, 1300), replay.Recorded);
        // P and Slow1 start together. At 50ms, CPU totals 100 + 600 * 50/300.
        Assert.Equal(new Replay.Cost(50, 200), replay.PriorFirst);
        Assert.Equal(-300d, replay.WallDeltaMs);
        Assert.Equal(-1100d, replay.CpuDeltaMs);
    }

    [Theory]
    [InlineData(20, 100, 80, 100, 120, 20)]
    [InlineData(300, 300, 50, 350, 350, 0)]
    public void PriorFailureOrderReplay_PassingAttempt_MoreLanesThanSlots_ReportsWallUnderBothOrdersAndPercentChange(
        int firstWall, int secondWall, int priorWall, int recordedWall, int priorFirstWall, int percent)
    {
        // In the positive case P fits in X's slot at 20ms. Promoting P makes Y wait until 20ms instead.
        var replay = Replay.Replay([Lane("X", firstWall, 10), Lane("Y", secondWall, 10), Lane("P", priorWall, 10)],
            2, ["P"]);

        Assert.Equal(new Replay.Cost(recordedWall, null), replay.Recorded);
        Assert.Equal(new Replay.Cost(priorFirstWall, null), replay.PriorFirst);
        Assert.Equal((double)percent, replay.WallChangePercent);
    }

    [Fact]
    public void PriorFailureOrderReplay_UnavailableLaneSample_ExcludesLaneWithReasonAndMarksAttemptIncomplete()
    {
        var replay = Replay.Replay([Lane("P", 50, 100),
            new("CpuMissing", GateLoadSample.Available(300), GateLoadSample.Unavailable("summary-missing")),
            new("WallMissing", GateLoadSample.Unavailable("wall-missing"), GateLoadSample.Available(100))], 2, ["P"], ["P"]);

        Assert.Equal("incomplete-lane-samples", replay.SkipReason);
        Assert.Collection(replay.LaneExclusions,
            excluded => Assert.Equal(new Replay.LaneExclusion("CpuMissing", "cpu-unavailable:summary-missing"), excluded),
            excluded => Assert.Equal(new Replay.LaneExclusion("WallMissing", "wall-unavailable:wall-missing"), excluded));
        Assert.Null(replay.Recorded);
        Assert.Null(replay.PriorFirst);
    }

    [Fact]
    public void FailedReplay_ZeroWallAndTiedCompletions_ChargeOnlyAdmittedLanes()
    {
        var replay = Replay.Replay([Lane("P", 0, 11), Lane("CurrentFailure", 0, 17), Lane("Queued", 0, 100)],
            2, ["P"], ["CurrentFailure"]);

        Assert.Equal(new Replay.Cost(0, 28), replay.Recorded);
        Assert.Equal(replay.Recorded, replay.PriorFirst);
    }

    [Fact]
    public void Verb_NoAttemptFollowsConfirmedFailure_PrintsZeroRowsAndSucceeds()
    {
        WriteAttempt("pass", Now.AddDays(-2));
        WriteAttempt("unconfirmed", Now.AddDays(-1), "P", confirmed: false);
        WriteAttempt("same-start-as-failure", Now);
        WriteAttempt("confirmed", Now, "P", confirmed: true);
        WriteAttempt("future", Now.AddDays(1), "P", confirmed: true);

        var text = Report();
        Assert.Contains("\teligible=0\treplayed=0\tskipped=0\t", text);
        Assert.DoesNotContain("\tattempt=", text);
        Assert.Contains("\tpassed_wall_change_percent=n/a\tpassed_wall_change_percent_unavailable_reason=no-passing-attempts", text);
        using var json = JsonDocument.Parse(Report("--json"));
        Assert.Empty(json.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal(0, json.RootElement.GetProperty("failed").GetProperty("recordedCpuMs").GetDouble());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("passed").GetProperty("wallChangePercent").ValueKind);
    }

    [Fact]
    public void Verb_DaysWindow_ExcludesOlderAttempts()
    {
        WriteAttempt("prior", Now.AddDays(-20), "tests: P");
        WriteAttempt("older", Now.AddDays(-3));
        WriteAttempt("at-cutoff", Now.AddDays(-1), null, true, ("tests: P", 0, 40, 80));
        WriteAttempt("future", Now.AddSeconds(1));

        using var json = JsonDocument.Parse(Report("--days", "1", "--json"));
        var report = json.RootElement;
        var row = Assert.Single(report.GetProperty("rows").EnumerateArray());
        Assert.Equal("at-cutoff", row.GetProperty("attempt").GetString());
        Assert.Equal(40, row.GetProperty("recordedWallMs").GetDouble());
        Assert.Equal(0, report.GetProperty("window").GetProperty("skipped").GetInt32());
    }

    [Fact]
    public void Verb_LatestFailedVerdictHasNoTests_DoesNotFallBackToOlderFailure()
    {
        WriteAttempt("older-confirmed", Now.AddDays(-3), "P");
        WriteAttempt("latest-unconfirmed", Now.AddDays(-2), "P", confirmed: false);
        WriteAttempt("passing-follow-up", Now.AddDays(-1));

        using var json = JsonDocument.Parse(Report("--days", "1", "--json"));
        Assert.Empty(json.RootElement.GetProperty("rows").EnumerateArray());
    }

    [Fact]
    public void Verb_ThroughQueryCommand_TextAndJsonCarryFailedTotalsAndPassingWallChange()
    {
        WriteAttempt("prior", Now.AddDays(-3), "tests: P");
        WriteAttempt("failed", Now.AddDays(-2), "tests: P", true,
            ("Slow2", 1, 300, 600), ("tests: P", 300, 50, 100), ("Slow1", 0, 300, 600));
        WriteAttempt("passed", Now.AddDays(-1), null, true,
            ("tests: P", 20, 80, 30), ("Y", 1, 100, 30), ("X", 0, 20, 30));
        WriteAttempt("incomplete", Now);

        // An oversized positive lookback keeps the fixed historical fixture within the live query window.
        string[] args = ["gate-stats", "prior-failure-replay", "--days", "2147483647"];
        CliCommandHelp.ThrowIfInvalidFlags(args);
        var workspace = Workspace;
        var text = CaptureConsole(() => CliGateStatsQueryCommand.Execute(args, workspace));
        Assert.Contains("\tfailed_count=1\tfailed_recorded_wall_ms=350\tfailed_prior_first_wall_ms=50" +
            "\tfailed_recorded_cpu_ms=1300\tfailed_prior_first_cpu_ms=200", text);
        Assert.Contains("\tpassed_count=1\tpassed_recorded_wall_ms=100\tpassed_prior_first_wall_ms=120" +
            "\tpassed_wall_delta_ms=20\tpassed_wall_change_percent=20", text);
        Assert.Contains("\tskip_reason=attempt-without-valid-lane-plan\tcount=1", text);

        var jsonArgs = args.Append("--json").ToArray();
        CliCommandHelp.ThrowIfInvalidFlags(jsonArgs);
        using var json = JsonDocument.Parse(CaptureConsole(() => CliGateStatsQueryCommand.Execute(jsonArgs, workspace)));
        var report = json.RootElement;
        Assert.Equal(new[] { "incomplete", "passed", "failed" },
            report.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("attempt").GetString()));
        var failed = report.GetProperty("failed");
        Assert.Equal(1, failed.GetProperty("count").GetInt32());
        Assert.Equal(350, failed.GetProperty("recordedWallMs").GetDouble());
        Assert.Equal(50, failed.GetProperty("priorFirstWallMs").GetDouble());
        Assert.Equal(1300, failed.GetProperty("recordedCpuMs").GetDouble());
        Assert.Equal(200, failed.GetProperty("priorFirstCpuMs").GetDouble());
        var passed = report.GetProperty("passed");
        Assert.Equal(1, passed.GetProperty("count").GetInt32());
        Assert.Equal(100, passed.GetProperty("recordedWallMs").GetDouble());
        Assert.Equal(120, passed.GetProperty("priorFirstWallMs").GetDouble());
        Assert.Equal(20, passed.GetProperty("wallChangePercent").GetDouble());
        Assert.Equal(1, report.GetProperty("window").GetProperty("skipped").GetInt32());
    }

    [Theory]
    [InlineData("C", null, "CAB")]
    [InlineData("A", null, "ABC")]
    [InlineData("missing", null, "ABC")]
    [InlineData("C", "B", "BAC")]
    public void PriorFailureOrder_MatchesLocalAdmissionOrderForSameChecks(string first, string? second, string expected)
    {
        string[] recorded = ["A", "B", "C"];
        string[] prior = second is null ? [first] : [first, second];
        var checks = Replay.RecordedChecks(recorded);
        var original = LocalAdmissionOrder.Order(checks, null).Select(item => item.Check.Name);
        var shipped = LocalAdmissionOrder.Order(checks, null, prior).Select(item => item.Check.Name);
        var replay = Replay.PriorFailureOrder(recorded, prior);

        Assert.Equal(recorded, original);
        Assert.Equal(expected.Select(name => name.ToString()), replay);
        Assert.Equal(shipped, replay);
    }

    [Theory]
    [InlineData("--days", "0")]
    [InlineData("--days", "1.5")]
    [InlineData("--days", "--json")]
    [InlineData("--last", "1")]
    [InlineData("--json", "--json")]
    public void Verb_InvalidArguments_UsesGateStatsUsage(string flag, string value) =>
        Assert.Equal(CliCommandHelp.GateStatsUsage, Assert.Throws<ArgumentException>(() => Report(flag, value)).Message);

    private static Replay.Lane Lane(string name, double wall, double cpu) =>
        new(name, GateLoadSample.Available(wall), GateLoadSample.Available(cpu));

    private string ReceiptPath
    {
        get
        {
            var path = GateLaneReceiptLedger.ResolveStorePath(Workspace.ExecutionDirectory);
            Assert.StartsWith(_root + Path.DirectorySeparatorChar, path, StringComparison.OrdinalIgnoreCase);
            return path;
        }
    }

    private string Report(params string[] flags)
    {
        using var output = new StringWriter();
        CliGateStatsPriorFailureReplayCommand.Execute(["gate-stats", "prior-failure-replay", .. flags],
            Workspace.OrchestratorDirectory, ReceiptPath, Now, output);
        return output.ToString();
    }

    private void WriteAttempt(string id, DateTimeOffset start, string? failingLane = null, bool confirmed = true,
        params (string Name, int Offset, int Wall, int Cpu)[] lanes)
    {
        var directory = Path.Combine(Workspace.OrchestratorDirectory, AcceptanceGateOutcomeLedger.AttemptRoot, Goal);
        Directory.CreateDirectory(directory);
        var prefix = Path.Combine(directory, id);
        var kind = AcceptanceAttemptResultRecord.GateDispatchKind;
        File.WriteAllText(prefix + ".attempt.json", JsonSerializer.Serialize(new { StartedAt = start, Kind = kind }, Json));
        var verdict = failingLane is null ? AcceptanceVerificationSummary.PassedWithNoUnmetCriteria :
            new AcceptanceVerificationSummary(false, [new(failingLane, false, 1, null,
                FailingTestIdentities: confirmed ? ["Fixture.Failing.Test"] : [])]);
        var result = new ConductorParallelAcceptanceRunArtifact("accepted", null, null, null, null, verdict,
            null, null, null, null, DispatchKind: kind);
        File.WriteAllText(prefix + ".result.json", JsonSerializer.Serialize(result, Json));
        if (lanes.Length == 0) return;

        var plan = new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, id,
            lanes.Select(lane => lane.Name.StartsWith("tests: ", StringComparison.Ordinal) ? lane.Name[7..] : lane.Name).ToArray(), []);
        File.WriteAllText(prefix + AcceptanceGateLanePlan.ArtifactSuffix, plan.ToJson());
        File.WriteAllText(prefix + ".out.log",
            "PHASE_PROGRESS goal=fixture phase=gate-phase-breakdown target=\"scope=verifier-run;shard_concurrency_effective=2;shard_concurrency_peak=2\"");
        var receiptPath = ReceiptPath;
        Directory.CreateDirectory(Path.GetDirectoryName(receiptPath)!);
        foreach (var lane in lanes)
        {
            var receipt = new
            {
                goal_id = Goal, lane = lane.Name, wall_ms = lane.Wall, cpu_ms = lane.Cpu,
                recorded_at = start.AddMilliseconds(lane.Offset + lane.Wall), attempt_id = id, run_ordinal = 0, placement = "local"
            };
            File.AppendAllText(receiptPath, JsonSerializer.Serialize(receipt) + Environment.NewLine);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
