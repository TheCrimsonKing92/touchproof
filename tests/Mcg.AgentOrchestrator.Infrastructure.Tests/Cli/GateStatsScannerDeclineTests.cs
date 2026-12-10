using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each test owns its artifact paths, attribution instances and writer.
public sealed class GateStatsScannerDeclineTests : CliTaskQueryTestSupport
{
    private const string Attempt = "attempt-0-20261207120000000-00000000000000000000000000000000";
    private const string WaitHeading = "Whole-attempt launch-lock wait (p95 is max across processes)";
    private static string AttemptWait =>
        $"attempt={Path.Combine("goal", Attempt)}\twait_ms_total=0.000\twait_p95_ms=0.000\twait_max_ms=0.000";

    [Fact]
    public void Launches_ReportsScannerDeclinesAcrossLanes()
    {
        using var fixture = new Fixture();
        var alpha = CreateAttribution();
        var beta = CreateAttribution();
        var nested = CreateAttribution();
        DeclineScan(alpha, "relative-worktree", nameof(WorktreeTreeDigest));
        DeclineScan(alpha, "relative-worktree", nameof(WorktreeTreeDigest));
        DeclineScan(alpha, fixture.Root, nameof(WorktreeTreeDigest));
        DeclineScan(beta, "relative-worktree", nameof(WorktreeTreeDigest));
        DeclineScan(beta, "relative-worktree", "PlanMemo");
        using (WorktreeChangeSetScanner.ForceDecline("forced test decline"))
            DeclineScan(beta, "relative-worktree", "WorkerBuildRepositoryFacts.Git");
        DeclineScan(nested, "relative-worktree", nameof(WorktreeTreeDigest));
        fixture.Preserve("alpha", [.. Teardown(nested, 41), .. Teardown(alpha, 42)]);
        fixture.Preserve("beta", Teardown(beta, 43));

        Assert.Equal(new[]
        {
            "site=WorktreeTreeDigest\treason=worktree_platform_or_root\tdeclines=3",
            "site=PlanMemo\treason=worktree_platform_or_root\tdeclines=1",
            "site=WorkerBuildRepositoryFacts.Git\treason=forced_test_decline\tdeclines=1",
            "site=WorktreeTreeDigest\treason=repository_discovery\tdeclines=1",
            WaitHeading, AttemptWait,
            "attempts=1\tskipped=0"
        }, fixture.Report());
        Assert.Equal(new[]
        {
            "site=WorktreeTreeDigest\treason=worktree_platform_or_root\tdeclines=3",
            WaitHeading, AttemptWait,
            "attempts=1\tskipped=0"
        }, fixture.Report("--top", "1"));
    }

    [Fact]
    public void Launches_AcceptsLegacySummary()
    {
        using var fixture = new Fixture();
        fixture.Preserve("legacy", Teardown(new LaunchLockAttribution(), 42));

        Assert.Equal([WaitHeading, AttemptWait, "attempts=1\tskipped=0"], fixture.Report());
    }

    [Theory]
    [InlineData("--scanner-declines", null)]
    [InlineData("--by-site", null)]
    [InlineData("--by-shape", null)]
    [InlineData("--by-image", null)]
    [InlineData("--class", "Example")]
    public void Launches_RejectsConflictingScannerDeclineFlags(string flag, string? value)
    {
        using var fixture = new Fixture();
        var error = Assert.Throws<ArgumentException>(() =>
            fixture.Report(value is null ? [flag] : [flag, value]));
        Assert.Equal(CliCommandHelp.GateStatsUsage, error.Message);
    }

    private static LaunchLockAttribution CreateAttribution()
    {
        var attribution = new LaunchLockAttribution();
        attribution.SetProvider(static () => nameof(GateStatsScannerDeclineTests));
        return attribution;
    }

    private static void DeclineScan(LaunchLockAttribution attribution, string root, string site) =>
        Assert.False(WorktreeChangeSetScanner.TryScan(root, key => key == "GIT_CONFIG" ? "unsupported" : null,
            static (_, _) => null, static _ => null, out _, out _, site: site, attribution: attribution));

    private static IEnumerable<string> Teardown(LaunchLockAttribution attribution, int processId) =>
        LaunchLockTelemetry.FormatTeardownLines(new LaunchLockCounters().Snapshot(), attribution, processId);

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = CreateTempDirectory();

        internal void Preserve(string lane, IEnumerable<string> lines)
        {
            var folder = Path.Combine(Root, "acceptance-gate-attempts", "goal");
            var prefix = Path.Combine(folder, Attempt);
            var trx = $"{prefix}.{lane}.trx";
            AcceptanceLaunchLockSummary.Preserve("unused", string.Join(Environment.NewLine, lines), trx, prefix);
        }

        internal string[] Report(params string[] flags)
        {
            using var output = new StringWriter();
            CliGateStatsLaunchesCommand.Execute(["gate-stats", "launches", "--scanner-declines", .. flags], Root, output);
            return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
