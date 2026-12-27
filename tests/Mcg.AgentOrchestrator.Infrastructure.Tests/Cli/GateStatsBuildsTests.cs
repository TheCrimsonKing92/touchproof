using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: hand-written ledgers and metadata use independently owned directories.
public sealed class GateStatsBuildsTests : CliTaskQueryTestSupport, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "build-stats", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Builds_ReportsOriginTotalsAndRepeatCpuExcludingCacheHits()
    {
        Write(
            Row("worker-check", "a", 1000, "none", "2026-11-09T10:00:00Z"),
            Row("gate", "a", 3000, "miss", "2026-11-09T11:00:00Z"),
            Row("train", "a", 200, "hit", "2026-11-09T12:00:00Z"),
            Row("pre-review-evidence", "b", 500, "none", "2026-11-09T13:00:00Z"));
        Assert.Equal(new[]
        {
            "origin=gate\tbuilds=1\tcpu_ms=3000\twall_ms=10\tcache_hits=0\tcpu_unavailable=0",
            "origin=worker-check\tbuilds=1\tcpu_ms=1000\twall_ms=10\tcache_hits=0\tcpu_unavailable=0",
            "origin=pre-review-evidence\tbuilds=1\tcpu_ms=500\twall_ms=10\tcache_hits=0\tcpu_unavailable=0",
            "origin=train\tbuilds=1\tcpu_ms=200\twall_ms=10\tcache_hits=1\tcpu_unavailable=0",
            "repeated_trees=1\trepeat_builds=1\trepeat_cpu_ms=3000",
            "repeat_basis_cpu_ms=4700\texcluded_origins=managed-rebuild",
            "tree=wbc1:git-tree:a\tcompiles=2\torigins=gate,worker-check\trepeat_cpu_ms=3000",
            "refusal origin=gate\treason=unspecified\tcount=1",
            "refusal origin=pre-review-evidence\treason=unspecified\tcount=1",
            "refusal origin=worker-check\treason=unspecified\tcount=1",
            "lines=4\tskipped=0"
        }, Report());
    }

    [Fact]
    public void Builds_FiltersByRecordedTimeAndSkipsMalformedRows()
    {
        Write(Row("gate", "a", 100, "miss", "0001-01-01T00:00:01Z"),
            Row("train", "a", 200, "miss", "9999-12-31T23:59:59Z"), "{broken", "{}");
        Assert.Equal(new[]
        {
            "origin=train\tbuilds=1\tcpu_ms=200\twall_ms=10\tcache_hits=0\tcpu_unavailable=0",
            "repeated_trees=0\trepeat_builds=0\trepeat_cpu_ms=0",
            "repeat_basis_cpu_ms=200\texcluded_origins=managed-rebuild",
            "refusal origin=train\treason=unspecified\tcount=1",
            "lines=4\tskipped=2"
        }, Report("--last-hours", "24"));
    }

    [Fact]
    public void Builds_DispatchesAsAReadOnlyQueryWithMissingLedger()
    {
        string[] args = ["gate-stats", "builds"];
        Assert.Equal(CliCommandCapability.QueryOnly, CliCommandCapabilities.Classify(args));
        Assert.True(CliReadOnlyCommandRunner.IsReadOnlyCommand(args));
        CliCommandHelp.ThrowIfInvalidFlags(args);
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var output = CaptureConsole(() => CliGateStatsQueryCommand.Execute(args, workspace));
        Assert.Contains("repeated_trees=0\trepeat_builds=0\trepeat_cpu_ms=0", output);
        Assert.Contains("lines=0\tskipped=0", output);
        Assert.False(Directory.Exists(workspace.OrchestratorDirectory));
        Assert.Contains("gate-stats builds [--last-hours <n>]", CliCommandHelp.GateStatsUsage);
    }

    [Theory]
    [InlineData("--last-hours")]
    [InlineData("--last-hours", "0")]
    [InlineData("--last-hours", "-1")]
    [InlineData("--last-hours", "NaN")]
    [InlineData("--last", "2")]
    [InlineData("--last-hours", "2", "--last-hours", "3")]
    public void Builds_RejectsInvalidArguments(params string[] flags) =>
        Assert.Equal(CliCommandHelp.GateStatsUsage, Assert.Throws<ArgumentException>(() => Report(flags)).Message);

    [Fact]
    public void Builds_OrdinaryRepository_ReadsMetadataAndLegacyRowsOnce()
    {
        var root = CreateRepositoryMetadata();
        var state = Path.Combine(root, ".orchestrator");
        Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(state, "build-receipts.jsonl"),
            Row("worker-check", "a", 100, "none", "2026-11-09T10:00:00Z") + Environment.NewLine);
        new BuildReceiptLedger().Record(root, new(DateTimeOffset.Parse("2026-11-09T11:00:00Z"),
            "goal", "gate", "wbc1:git-tree:a", ["App/App.csproj"], 10, 200, null, "miss"));
        Assert.Single(File.ReadAllLines(Path.Combine(root, ".git", ".orchestrator", "build-receipts.jsonl")));

        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var output = CaptureConsole(() => CliGateStatsQueryCommand.Execute(["gate-stats", "builds"], workspace));

        Assert.Contains("origin=worker-check\tbuilds=1\tcpu_ms=100", output);
        Assert.Contains("origin=gate\tbuilds=1\tcpu_ms=200", output);
        Assert.Contains("repeated_trees=1\trepeat_builds=1\trepeat_cpu_ms=200", output);
        Assert.Contains("lines=2\tskipped=0", output);
    }

    [Fact]
    public void Builds_ExternalState_AlsoReadsScriptFallbackReceipts()
    {
        var root = CreateRepositoryMetadata();
        Write(Row("gate", "a", 200, "miss", "2026-11-09T11:00:00Z"));
        var fallback = BuildReceiptLedger.ResolveStorePath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(fallback)!);
        File.WriteAllText(fallback, Row("worker-check", "a", 100, "none", "2026-11-09T10:00:00Z") + Environment.NewLine);
        using var output = new StringWriter();

        CliGateStatsBuildsCommand.Execute(["gate-stats", "builds"], _root, output, worktreePath: root);

        Assert.Contains("origin=gate\tbuilds=1\tcpu_ms=200", output.ToString());
        Assert.Contains("origin=worker-check\tbuilds=1\tcpu_ms=100", output.ToString());
        Assert.Contains("repeated_trees=1\trepeat_builds=1\trepeat_cpu_ms=200", output.ToString());
        Assert.Contains("lines=2\tskipped=0", output.ToString());
    }

    [Fact]
    public void Builds_GroupsRefusalsAndExcludesManagedRebuildFromRepeatCpu()
    {
        const string at = "2026-11-09T10:00:00Z";
        Write(WithReason("managed-rebuild", "a", 900, "none", at, "excluded:managed-rebuild-isolated"),
            WithReason("worker-check", "a", 0, "hit", at, "ignored"),
            WithReason("worker-check", "a", 50, "miss", at, "not-found"),
            WithReason("gate", "a", 100, "miss", at, "not-found"),
            WithReason("gate", "b", 100, "miss", at, "not-found"),
            WithReason("gate", "c", 100, "miss", at, "hash-mismatch"));

        var lines = Report();
        Assert.Contains("origin=worker-check\tbuilds=2\tcpu_ms=50\twall_ms=20\tcache_hits=1\tcpu_unavailable=0", lines);
        Assert.Contains("repeated_trees=1\trepeat_builds=1\trepeat_cpu_ms=100", lines);
        Assert.Contains("repeat_basis_cpu_ms=350\texcluded_origins=managed-rebuild", lines);
        Assert.Equal(new[]
        {
            "refusal origin=gate\treason=hash-mismatch\tcount=1",
            "refusal origin=gate\treason=not-found\tcount=2",
            "refusal origin=managed-rebuild\treason=excluded:managed-rebuild-isolated\tcount=1",
            "refusal origin=worker-check\treason=not-found\tcount=1"
        }, lines.Where(line => line.StartsWith("refusal ", StringComparison.Ordinal)));

        static string WithReason(string origin, string tree, int cpu, string cache, string time, string reason) =>
            new Mcg.AgentOrchestrator.Core.BuildReceipt(DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture),
                "goal", origin, "wbc1:git-tree:" + tree, ["app.csproj"], 10, cpu, null, cache, RefusalReason: reason).ToJson();
    }

    private string CreateRepositoryMetadata()
    {
        var root = Path.Combine(_root, "repository");
        Directory.CreateDirectory(Path.Combine(root, ".git", "objects"));
        Directory.CreateDirectory(Path.Combine(root, ".git", "refs", "heads"));
        File.WriteAllText(Path.Combine(root, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(root, ".git", "config"), "[core]\n\trepositoryformatversion = 0\n\tbare = false\n");
        return root;
    }

    private void Write(params string[] lines)
    {
        Directory.CreateDirectory(_root);
        File.WriteAllLines(Path.Combine(_root, "build-receipts.jsonl"), lines);
    }

    private string[] Report(params string[] flags)
    {
        using var output = new StringWriter();
        CliGateStatsBuildsCommand.Execute(["gate-stats", "builds", .. flags], _root, output);
        return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    private static string Row(string origin, string tree, int cpu, string cache, string at) =>
        $$"""{"version":1,"recorded_at":"{{at}}","goal_id":"goal","origin":"{{origin}}","tree_digest":"wbc1:git-tree:{{tree}}","projects":["app.csproj"],"wall_ms":10,"cpu_ms":{{cpu}},"cpu_ms_unavailable_reason":null,"cache":"{{cache}}"}""";

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
