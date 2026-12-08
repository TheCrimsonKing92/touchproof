using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Xunit;

public sealed class GateStatsTrendTests : CliTaskQueryTestSupport
{
    private const string BuildA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string BuildB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string FullAttempt = "operator-gate-20261207002300000-00000000000000000000000000000001";
    private static readonly DateTimeOffset Origin = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Trend_TwoAdoptedBuildsReportPerBuildRowsExcludingShortAndFaultedGates()
    {
        using var fixture = new Fixture();
        fixture.PopulateBuilds();
        string[] args = ["gate-stats", "trend"];
        CliCommandHelp.ThrowIfInvalidFlags(args);
        var output = Rows(CaptureConsole(() => CliGateStatsQueryCommand.Execute(args, fixture.Workspace)));

        Assert.Equal(4, output.Length);
        Assert.Equal("filters\tsince=unavailable\twindow=unavailable", output[0]);
        Assert.Equal($"build=1\tcommit={BuildA}\tadopted_at={Utc(0)}\t" +
            "solo=2\ttrain=1\ttotal_min_median=8.000\ttotal_min_p90=10.000\ttotal_samples=3\t" +
            "longest_lane_min_median=4.000\tlongest_lane_samples=3\t" +
            "git_launches_solo_median=4.5\tgit_launches_solo_samples=2\tgit_launches_train_median=15\tgit_launches_train_samples=1\t" +
            "total_launches_solo_median=12.5\ttotal_launches_solo_samples=2\ttotal_launches_train_median=50\ttotal_launches_train_samples=1", output[1]);
        Assert.Equal($"build=2\tcommit={BuildB}\tadopted_at={Utc(15)}\t" +
            "solo=1\ttrain=1\ttotal_min_median=9.001\ttotal_min_p90=11.002\ttotal_samples=2\t" +
            "longest_lane_min_median=4.000\tlongest_lane_samples=2\t" +
            "git_launches_solo_median=8\tgit_launches_solo_samples=1\tgit_launches_train_median=2\tgit_launches_train_samples=1\t" +
            "total_launches_solo_median=21\ttotal_launches_solo_samples=1\ttotal_launches_train_median=9\ttotal_launches_train_samples=1", output[2]);
        Assert.Equal($"full_verification\tbuild=2\tattempt={FullAttempt}\tstarted_at={Utc(22)}\toutcome=passed\t" +
            "total_launches=170\tgit_launches=70\tpartial=false", output[3]);
    }

    [Fact]
    public void Trend_ZeroLaunchLaneSummaryCountsAsZeroGitLaunches()
    {
        using var fixture = new Fixture();
        fixture.FullVerification((100, 40), (0, null), (70, 30));

        var report = fixture.Report();

        Assert.Equal($"full_verification\tbuild=1\tattempt={FullAttempt}\tstarted_at={Utc(22)}\toutcome=passed\t" +
            "total_launches=170\tgit_launches=70\tpartial=false", Rows(report.Output)[^1]);
        Assert.DoesNotContain("total and/or git launch count unavailable", report.Errors, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "105", "total and/or git launch count unavailable")]
    [InlineData(false, "unavailable", "launch-lock summaries unavailable")]
    public void Trend_PositiveLaneWithoutImageOrMissingSummaryStaysPartial(
        bool positiveLaneWithoutImage, string expectedTotal, string expectedWarning)
    {
        using var fixture = new Fixture();
        if (positiveLaneWithoutImage)
            fixture.FullVerification((100, 40), (5, null));
        else
            File.WriteAllText(fixture.FullVerification() + ".lane-0.trx", "");

        var report = fixture.Report();

        Assert.Equal($"full_verification\tbuild=1\tattempt={FullAttempt}\tstarted_at={Utc(22)}\toutcome=passed\t" +
            $"total_launches={expectedTotal}\tgit_launches=unavailable\tpartial=true", Rows(report.Output)[^1]);
        Assert.Contains(expectedWarning, report.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public void Trend_WindowReportsExactlyLastNRoutineGatesAcrossBuildBoundary()
    {
        using var fixture = new Fixture();
        fixture.Adopt(0, BuildA);
        fixture.Adopt(10, BuildB);
        // The start-time tie straddles the cutoff. "b" sorts after "a" and must be the solo gate retained.
        fixture.Gate("b", 2, 480_000, 180_000, [(11, 4)]);
        fixture.Gate("a", 2, 420_000, 120_000, [(9, 3)]);
        fixture.Gate("c", 5, 720_000, 240_000, [(15, 5)], kind: "train");
        fixture.Gate("d", 10, 1_080_000, 420_000, [(21, 10)], kind: "train");
        fixture.Gate("faulted", 25, 4_800_000, 600_000, [(999, 900)], outcome: "faulted");
        fixture.Gate("short", 26, 299_999, 50_000, [(999, 900)]);

        var output = Rows(fixture.Report("--window", "3").Output);
        var unfiltered = Rows(fixture.Report().Output);
        Assert.Equal(unfiltered[1..], output[1..^1]);
        Assert.Equal("window\trequested=3\tactual=3\tsolo=1\ttrain=2\ttotal_min_median=12.000\ttotal_min_p90=18.000\ttotal_samples=3\t" +
            "longest_lane_min_median=4.000\tlongest_lane_samples=3\t" +
            "git_launches_solo_median=4\tgit_launches_solo_samples=1\tgit_launches_train_median=7.5\tgit_launches_train_samples=2\t" +
            "total_launches_solo_median=11\ttotal_launches_solo_samples=1\ttotal_launches_train_median=18\ttotal_launches_train_samples=2", output[^1]);
        Assert.StartsWith("window\trequested=99\tactual=4\tsolo=2\ttrain=2\ttotal_min_median=10.000\ttotal_min_p90=18.000\ttotal_samples=4\t",
            Rows(fixture.Report("--window", "99").Output)[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void Trend_JsonCarriesTextValuesUnderVersionedSchema()
    {
        using var fixture = new Fixture();
        fixture.PopulateBuilds();
        fixture.Event(37, $"MAIN_FULL_VERIFICATION result=started commit={BuildB} intervalSeconds=21600");
        fixture.Adopt(40, BuildA);
        string[] flags = ["--since", "2026-12-07T01:01:00+01:00", "--window", "3"];
        var json = fixture.Report([.. flags, "--json"]);
        using var document = JsonDocument.Parse(json.Output);
        var envelope = document.RootElement;
        Assert.Equal("mcg.gate-stats-trend", envelope.GetProperty("schema").GetString());
        Assert.Equal(1, envelope.GetProperty("schemaVersion").GetInt32());
        Assert.EndsWith("Z", envelope.GetProperty("generatedAt").GetString(), StringComparison.Ordinal);
        var command = fixture.Report(flags);
        var text = Rows(command.Output);
        Assert.Equal(command.Errors, json.Errors);
        Assert.Contains("launch-lock summaries unavailable", json.Errors, StringComparison.Ordinal);

        var payload = envelope.GetProperty("payload");
        var filters = payload.GetProperty("filters");
        Assert.Equal($"filters\tsince={Cell(filters, "since")}\twindow={Cell(filters, "window")}", text[0]);
        var builds = payload.GetProperty("builds").EnumerateArray().ToArray();
        Assert.Equal(new[] { BuildA, BuildB, BuildA }, builds.Select(build => build.GetProperty("commit").GetString()));
        Assert.Equal(JsonValueKind.Null, builds[2].GetProperty("totalMinutes").GetProperty("median").ValueKind);
        var index = 1;
        for (var i = 0; i < builds.Length; i++)
        {
            var build = builds[i];
            Assert.Equal($"build={i + 1}\tcommit={Cell(build, "commit")}\tadopted_at={Cell(build, "adoptedAt")}\t{RoutineCells(build)}", text[index++]);
            foreach (var full in build.GetProperty("fullVerifications").EnumerateArray())
                Assert.Equal($"full_verification\tbuild={i + 1}\tattempt={Cell(full, "attemptId")}\tstarted_at={Cell(full, "startedAt")}\t" +
                    $"outcome={Cell(full, "outcome")}\ttotal_launches={Cell(full, "totalLaunches")}\tgit_launches={Cell(full, "gitLaunches")}\tpartial={Cell(full, "partial")}",
                    text[index++]);
        }
        var window = payload.GetProperty("window");
        Assert.Equal($"window\trequested={Cell(window, "requested")}\tactual={Cell(window, "actual")}\t{RoutineCells(window)}", text[index++]);
        Assert.Equal(index, text.Length);
        Assert.Equal("running", builds[1].GetProperty("fullVerifications")[1].GetProperty("outcome").GetString());
        Assert.True(builds[1].GetProperty("fullVerifications")[1].GetProperty("partial").GetBoolean());
    }

    [Fact]
    public void Trend_SinceRetainsActivePeriodAndUsesRecordedOrderForTiedAdoptions()
    {
        using var fixture = new Fixture();
        fixture.Adopt(0, BuildA, rotated: true);
        fixture.Adopt(10, BuildA, rotated: true);
        fixture.Adopt(15, BuildB, rotated: true);
        fixture.Adopt(15, BuildB);
        fixture.Adopt(15, BuildA);
        fixture.Gate("excluded", 11, 300_000, 120_000, [(10, 3)]);
        fixture.Gate("boundary", 12, 300_000, 120_000, [(10, 3)]);
        fixture.Gate("tied", 15, 360_000, 120_000, [(20, 6)]);

        var rows = Rows(fixture.Report("--since", Utc(12)).Output);
        Assert.Equal(4, rows.Length);
        Assert.StartsWith($"build=1\tcommit={BuildA}\tadopted_at={Utc(0)}\tsolo=1\ttrain=0\ttotal_min_median=5.000", rows[1], StringComparison.Ordinal);
        Assert.StartsWith($"build=2\tcommit={BuildB}\tadopted_at={Utc(15)}\tsolo=0\ttrain=0\ttotal_min_median=unavailable", rows[2], StringComparison.Ordinal);
        Assert.StartsWith($"build=3\tcommit={BuildA}\tadopted_at={Utc(15)}\tsolo=1\ttrain=0\ttotal_min_median=6.000", rows[3], StringComparison.Ordinal);
    }

    [Fact]
    public void Trend_ReportsMissingAdoptionAndRetainsGatesWithMissingMetrics()
    {
        using var fixture = new Fixture();
        fixture.Gate("unattributed", 0, 300_000, 120_000, [(10, 3)]);
        fixture.Adopt(5, BuildA);
        fixture.Gate("missing", 6, 360_000, null, []);

        var invalid = Assert.Throws<InvalidOperationException>(() => fixture.Report());
        Assert.Contains("unattributed", invalid.Message, StringComparison.Ordinal);
        Assert.Contains("missing FLEET_BUILD_ADOPTED history", invalid.Message, StringComparison.Ordinal);
        var report = fixture.Report("--since", Utc(5), "--json");
        using var json = JsonDocument.Parse(report.Output);
        var row = json.RootElement.GetProperty("payload").GetProperty("builds")[0];
        Assert.Equal(1, row.GetProperty("soloCount").GetInt32());
        Assert.Equal(6m, row.GetProperty("totalMinutes").GetProperty("median").GetDecimal());
        Assert.Equal(0, row.GetProperty("longestLaneMinutes").GetProperty("samples").GetInt32());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("longestLaneMinutes").GetProperty("median").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("gitLaunches").GetProperty("solo").GetProperty("median").ValueKind);
        Assert.Contains("longest_lane_ms unavailable", report.Errors, StringComparison.Ordinal);
        Assert.Contains("launch-lock summaries unavailable", report.Errors, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--since", "2026-12-07T00:00:00")]
    [InlineData("--window", "0")]
    [InlineData("--window", "2147483648")]
    [InlineData("--window", null)]
    [InlineData("--json", "--json")]
    public void Trend_RejectsInvalidOptions(string flag, string? value)
    {
        using var fixture = new Fixture();
        var error = Assert.Throws<ArgumentException>(() => fixture.Report(value is null ? [flag] : [flag, value]));
        Assert.Contains(flag, error.Message, StringComparison.Ordinal);
        Assert.Contains("gate-stats trend [--since <iso-time>] [--window <n>] [--json]", error.Message, StringComparison.Ordinal);
    }

    private static string RoutineCells(JsonElement row)
    {
        var total = row.GetProperty("totalMinutes");
        var lane = row.GetProperty("longestLaneMinutes");
        return $"solo={Cell(row, "soloCount")}\ttrain={Cell(row, "trainCount")}\ttotal_min_median={Cell(total, "median")}\t" +
            $"total_min_p90={Cell(total, "p90")}\ttotal_samples={Cell(total, "samples")}\t" +
            $"longest_lane_min_median={Cell(lane, "median")}\tlongest_lane_samples={Cell(lane, "samples")}\t" +
            $"{LaunchCells("git_launches", row.GetProperty("gitLaunches"))}\t{LaunchCells("total_launches", row.GetProperty("totalLaunches"))}";
    }

    private static string LaunchCells(string name, JsonElement metric)
    {
        var solo = metric.GetProperty("solo");
        var train = metric.GetProperty("train");
        return $"{name}_solo_median={Cell(solo, "median")}\t{name}_solo_samples={Cell(solo, "samples")}\t" +
            $"{name}_train_median={Cell(train, "median")}\t{name}_train_samples={Cell(train, "samples")}";
    }

    private static string Cell(JsonElement row, string name)
    {
        var value = row.GetProperty(name);
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Null => "unavailable",
            _ => value.GetRawText()
        };
    }

    private static string[] Rows(string output) => output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    private static string Utc(int minutes) => Origin.AddMinutes(minutes).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = CreateTempDirectory();
        private string RepositoryDirectory => Path.Combine(_root, "artifact repository");
        internal OrchestratorWorkspace Workspace => OrchestratorWorkspace.ForDirectory(_root)
            with { ExecutionDirectory = RepositoryDirectory };
        private string SoloRoot => Path.Combine(Workspace.OrchestratorDirectory, "acceptance-gate-attempts");
        private string RepositorySoloRoot => Path.Combine(RepositoryDirectory, ".orchestrator", "acceptance-gate-attempts");

        internal void PopulateBuilds()
        {
            Adopt(0, BuildA, rotated: true);
            Event(14, "MAIN_FULL_VERIFICATION result=configured intervalSeconds=21600");
            Adopt(15, BuildB);
            Gate("early", 1, 300_000, 120_000, [(10, 3)]);
            Gate("crosses-build", 8, 600_000, 240_000, [(15, 6)], outcome: "failed");
            Gate("train-a", 3, 480_000, 360_000, [(40, 12), (10, 3)], kind: "train");
            Gate("at-adoption", 15, 660_120, 300_000, [(21, 8)], earlierTotalMs: 4_560_000);
            Gate("train-b", 18, 420_000, 180_000, [(9, 2)], kind: "cohort");
            Gate("short", 20, 299_999, 59_000, [(800, 700)]);
            Gate("faulted", 21, 5_400_000, 540_000, [(900, 800)], outcome: "faulted");
            Gate("cancelled", 22, 4_800_000, 480_000, [(800, 600)], outcome: "cancelled");
            Gate("focused", 28, 4_800_000, 480_000, [(800, 600)], kind: "pre-review");

            Event(22, $"MAIN_FULL_VERIFICATION result=started commit={BuildB} intervalSeconds=21600");
            Event(36, $"MAIN_FULL_VERIFICATION result=passed commit={BuildB} durationSeconds=840");
            Event(36, $"MAIN_FULL_VERIFICATION result=item-pending commit={BuildB} detail=database busy");
            var prefix = Path.Combine(RepositorySoloRoot, "operator", FullAttempt);
            Summary(prefix, 0, 100, 40);
            Summary(prefix, 1, 70, 30);
            Summary(Path.Combine(SoloRoot, "operator", "operator-gate-20261207001000000-00000000000000000000000000000002"), 0, 999, 999);
        }

        internal string FullVerification(params (int Total, int? Git)[] lanes)
        {
            Adopt(0, BuildA);
            Event(22, $"MAIN_FULL_VERIFICATION result=started commit={BuildA} intervalSeconds=21600");
            Event(36, $"MAIN_FULL_VERIFICATION result=passed commit={BuildA} durationSeconds=840");
            var directory = Path.Combine(RepositorySoloRoot, "operator");
            Directory.CreateDirectory(directory);
            var prefix = Path.Combine(directory, FullAttempt);
            for (var lane = 0; lane < lanes.Length; lane++)
            {
                var (total, git) = lanes[lane];
                if (git is { } count)
                    Summary(prefix, lane, total, count);
                else
                    WriteSummary(prefix, lane, total);
            }
            return prefix;
        }

        internal void Adopt(int minutes, string commit, bool rotated = false) =>
            Event(minutes, $"FLEET_BUILD_ADOPTED commit={commit}", rotated);

        internal void Event(int minutes, string detail, bool rotated = false)
        {
            var path = Workspace.ConductEventsLogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (rotated) path = Path.Combine(Path.GetDirectoryName(path)!,
                Path.GetFileNameWithoutExtension(path) + "-20261207001400" + Path.GetExtension(path));
            File.AppendAllLines(path, [JsonSerializer.Serialize(new { timestamp = Utc(minutes), detail })]);
        }

        internal void Gate(string id, int start, int totalMs, int? laneMs, (int Total, int Git)[] counts,
            string kind = "gate", string outcome = "completed", int? earlierTotalMs = null)
        {
            var train = kind is "train" or "cohort";
            var directory = train ? Path.Combine(Workspace.OrchestratorDirectory, "grouped-gate-attempts", id)
                : Path.Combine(SoloRoot, "goal");
            Directory.CreateDirectory(directory);
            var prefix = Path.Combine(directory, id);
            File.WriteAllText(prefix + ".attempt.json", JsonSerializer.Serialize(new { attemptId = id, startedAt = Utc(start), kind }));
            var launches = train ? Path.Combine(RepositorySoloRoot, "train member", $"goal-gate-{id}") : prefix;
            for (var i = 0; i < counts.Length; i++) Summary(launches, i, counts[i].Total, counts[i].Git);
            var observed = Origin.AddMinutes(start).AddMilliseconds(totalMs).ToString("O", CultureInfo.InvariantCulture);
            var longest = laneMs?.ToString(CultureInfo.InvariantCulture) ?? "unavailable";
            string Breakdown(int total) => FormattableString.Invariant(
                $"PHASE_PROGRESS goal=goal phase=gate-phase-breakdown target=scope=verifier-run;outcome={outcome};total_ms={total};longest_lane_ms={longest} heartbeat=unknown ts={observed}");
            var lines = new List<string>();
            if (earlierTotalMs is { } earlier) lines.Add(Breakdown(earlier));
            if (train)
            {
                lines.Add($"PHASE_PROGRESS phase=execute target=\"test heartbeat=ignore me\" heartbeat=\"{launches}.lane.gate-heartbeat.json\" ts={observed}");
                lines.Add(lines[^1]);
            }
            lines.Add(Breakdown(totalMs));
            File.WriteAllLines(prefix + ".out.log", lines);
        }

        private static void Summary(string prefix, int lane, int total, int git) =>
            WriteSummary(prefix, lane, total, Image("a", git / 2), Image("b", git - git / 2));

        private static void WriteSummary(string prefix, int lane, int total, params string[] images)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(prefix)!);
            File.WriteAllLines($"{prefix}.lane-{lane}.launch-lock-summary.txt",
                [FormattableString.Invariant($"LAUNCH_LOCK_SUMMARY pid=42 launches={total}"), .. images]);
        }

        private static string Image(string name, int git) => FormattableString.Invariant(
            $"LAUNCH_LOCK_BY_IMAGE pid=42 class={name} git={git} powershell=0 pwsh=0 icacls=0 cmd=0 dotnet=0 other=0");

        internal (string Output, string Errors) Report(params string[] flags)
        {
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            using var errors = new StringWriter(CultureInfo.InvariantCulture);
            CliGateStatsTrendCommand.Execute(["gate-stats", "trend", .. flags], Workspace.OrchestratorDirectory,
                Workspace.ConductEventsLogPath, output, errors, repositoryDirectory: Workspace.ExecutionDirectory);
            return (output.ToString(), errors.ToString());
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
