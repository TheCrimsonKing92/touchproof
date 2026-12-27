using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Infrastructure;

// Each test owns its attribution, repository and gate artifacts.
public sealed class GitMetadataLookupDeclineReasonTests
{
    private static LaunchLockAttribution Active()
    {
        var attribution = new LaunchLockAttribution();
        attribution.SetProvider(static () => nameof(GitMetadataLookupDeclineReasonTests));
        return attribution;
    }

    [Fact]
    public void EachMissRecordsOneReasonAndSuccessRecordsNone()
    {
        using var fixture = new InProcessGitFixture();
        void Check(string[] arguments, Func<string, string?> environment, string site, string reason)
        {
            var attribution = Active();
            Assert.False(GitMetadataLookup.TryAnswerRead(fixture.Worktree, arguments, environment, out _, attribution));
            Assert.Equal($"LAUNCH_LOCK_SCANNER_DECLINE pid=42 site=GitMetadataLookup.{site} reason={reason} declines=1",
                Assert.Single(attribution.FormatScannerDeclines(42)));
        }

        Check(["rev-parse", "--verify", "refs/heads/absent"], _ => null, "rev_parse_verify_ref", "ref_not_found");
        Check(["rev-parse", "--abbrev-ref", "HEAD"], _ => null, "rev_parse_unsupported", "unsupported_shape");
        Check(["rev-parse", "HEAD"], key => key == "GIT_DIR" ? "other" : null, "rev_parse_ref", "environment_override");
        Check(["rev-parse", "--verify", "HEAD"], _ => throw new InvalidOperationException(),
            "rev_parse_verify_ref", "InvalidOperationException");

        var success = Active();
        Assert.True(GitMetadataLookup.TryAnswerRead(fixture.Worktree, ["rev-parse", "--verify", "HEAD"],
            _ => null, out var answer, success));
        Assert.Equal(fixture.Git("rev-parse", "--verify", "HEAD") + "\n", answer.Output);
        Assert.Empty(success.FormatScannerDeclines(42));
    }

    [Fact]
    public void ScannerDeclinesAggregatesByShapeAndReason()
    {
        using var fixture = new InProcessGitFixture();
        var attribution = Active();
        void Override(params string[] operands) =>
            Assert.False(GitMetadataLookup.TryAnswerRead(fixture.Worktree, ["rev-parse", .. operands],
                key => key == "GIT_DIR" ? "other" : null, out _, attribution));

        Override("HEAD");
        Override("HEAD");
        Override("HEAD^");
        Override("--verify", "HEAD");
        Override("--verify", "HEAD^{tree}");
        Override("--show-toplevel");
        Override("--verify", "--quiet", "HEAD");
        Assert.False(GitMetadataLookup.TryAnswerRead(fixture.Worktree, ["rev-parse", "refs/heads/absent"],
            _ => null, out _, attribution));

        var lines = LaunchLockTelemetry.FormatTeardownLines(new LaunchLockCounters().Snapshot(), attribution, 42);
        var prefix = Path.Combine(fixture.Repository, "acceptance-gate-attempts", "goal",
            "attempt-0-20261207120000000-00000000000000000000000000000000");
        AcceptanceLaunchLockSummary.Preserve("unused", string.Join(Environment.NewLine, lines), prefix + ".alpha.trx", prefix);
        using var output = new StringWriter();
        CliGateStatsLaunchesCommand.Execute(["gate-stats", "launches", "--scanner-declines"], fixture.Repository, output);
        var rows = output.ToString().Split(Environment.NewLine).Where(line => line.StartsWith("site=", StringComparison.Ordinal));
        Assert.Equal(new[]
        {
            "site=GitMetadataLookup.rev_parse_ref\treason=environment_override\tdeclines=2",
            "site=GitMetadataLookup.rev_parse_ref\treason=ref_not_found\tdeclines=1",
            "site=GitMetadataLookup.rev_parse_rev_expr\treason=environment_override\tdeclines=1",
            "site=GitMetadataLookup.rev_parse_show_toplevel\treason=environment_override\tdeclines=1",
            "site=GitMetadataLookup.rev_parse_verify_quiet_ref\treason=environment_override\tdeclines=1",
            "site=GitMetadataLookup.rev_parse_verify_ref\treason=environment_override\tdeclines=1",
            "site=GitMetadataLookup.rev_parse_verify_rev_expr\treason=environment_override\tdeclines=1"
        }, rows);
    }
}
