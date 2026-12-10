using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its artifact directory and reads only this class's launch rows.
public sealed class GitLaunchShapeAttributionTests : IDisposable
{
    private const string ProbeSite = "InfrastructureTestSupport.RunGitProbeWithOwnedFileCapture";
    private readonly string root = InfrastructureTestSupport.CreateTempDirectory();

    [Fact]
    public void RecordedShapes_GitCliProbeAndNonGit_MapArgumentForms()
    {
        if (!OperatingSystem.IsWindows()) return;

        var writer = new FixtureRepositoryWriter(root);
        writer.Initialize();
        var identity = new FixtureRepositoryWriter.Identity("Launch fixture", "fixture@example.test", DateTimeOffset.UnixEpoch);
        var head = writer.WriteSnapshot(new Dictionary<string, byte[]>(), [], "seed", identity);
        writer.WriteRef("refs/heads/main", head);

        var attribution = LaunchLockTelemetry.Attribution;
        var classKey = typeof(GitLaunchShapeAttributionTests).FullName!;
        var before = attribution.ShapeSnapshot().Where(row => row.Key == classKey)
            .ToDictionary(row => row.Site, row => row.Launches);

        var direct = GitCli.RunDirect(root, "-c", "core.autocrlf=false", "rev-parse", "--verify", "HEAD^{tree}");
        Assert.True(direct.Succeeded, direct.Error);
        Assert.True(direct.ProcessStarted);
        var probe = InfrastructureTestSupport.RunGitProbe(root, ["rev-parse", "refs/heads/main"],
            beforeOwnedExitObservation: _ => { });
        Assert.True(probe.Succeeded, probe.StandardError);
        Assert.Equal(head, probe.StandardOutput.Trim());
        var interpreter = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "/d", "/c", "exit", "0" }
        };
        var nonGit = InfrastructureTestSupport.RunGitProbeWithOwnedFileCapture(interpreter, root,
            "cmd.exe /d /c exit 0", "test fixture", null, null, string.Empty);
        Assert.True(nonGit.Succeeded, nonGit.StandardError);

        var delta = attribution.ShapeSnapshot().Where(row => row.Key == classKey)
            .Select(row => row with { Launches = row.Launches - before.GetValueOrDefault(row.Site) })
            .Where(row => row.Launches > 0).ToArray();
        Assert.Equal(3, delta.Length);
        Assert.All(delta, row => Assert.Equal(1L, row.Launches));
        var cliRow = Assert.Single(delta, row => row.Site.Git == "rev-parse" && row.Site.Site != ProbeSite);
        Assert.Equal("rev-parse --verify <rev-expr>", cliRow.Site.Shape);
        Assert.Contains(delta, row => row.Site == new LaunchLockSite(ProbeSite, "rev-parse", "rev-parse <ref>"));
        Assert.Contains(delta, row => row.Site == new LaunchLockSite(ProbeSite, "-", "-"));

        var formatted = LaunchLockSiteFormatter.FormatByShape(
            attribution.Snapshot().Where(row => row.Key == classKey).ToArray(), delta, 42).ToArray();
        Assert.Contains($"LAUNCH_LOCK_BY_SHAPE pid=42 class={classKey} site={cliRow.Site.Site} git=rev-parse shape=rev-parse_--verify_<rev-expr> launches=1", formatted);
        Assert.Contains($"LAUNCH_LOCK_BY_SHAPE pid=42 class={classKey} site={ProbeSite} git=rev-parse shape=rev-parse_<ref> launches=1", formatted);
        Assert.Contains($"LAUNCH_LOCK_BY_SHAPE pid=42 class={classKey} site={ProbeSite} git=- shape=- launches=1", formatted);
    }

    [Theory]
    [InlineData("rev-parse --verify", "rev-parse", "--verify")]
    [InlineData("log --format=<value>", "log", "--format=private=value")]
    [InlineData("diff -Ssecret -Gpattern", "diff", "-Ssecret", "-Gpattern")]
    [InlineData("log -n10", "log", "-n10")]
    [InlineData("rev-parse <sha>", "rev-parse", "0123456789abcdef0123456789abcdef01234567")]
    [InlineData("rev-parse <sha>", "rev-parse", "0123456789ABCdef0123456789ABCdef0123456789ABCdef0123456789ABCdef")]
    [InlineData("rev-parse <value>", "rev-parse", "0123456789abcdef0123456789abcdef0123456")]
    [InlineData("rev-parse <ref>", "rev-parse", "HEAD")]
    [InlineData("rev-parse <ref>", "rev-parse", "FETCH_HEAD")]
    [InlineData("rev-parse <ref>", "rev-parse", "ORIG_HEAD")]
    [InlineData("rev-parse <ref>", "rev-parse", "MERGE_HEAD")]
    [InlineData("rev-parse <ref>", "rev-parse", "refs/heads/topic..other")]
    [InlineData("rev-parse <rev-expr>", "rev-parse", "HEAD^{tree}")]
    [InlineData("rev-parse <rev-expr>", "rev-parse", "HEAD~1")]
    [InlineData("rev-parse <rev-expr>", "rev-parse", "HEAD:path")]
    [InlineData("rev-parse <rev-expr>", "rev-parse", "HEAD@{1}")]
    [InlineData("rev-parse <rev-expr>", "rev-parse", "main..topic")]
    [InlineData("rev-parse <value>", "rev-parse", "topic")]
    [InlineData("rev-parse <value>", "rev-parse", "head")]
    [InlineData("status", "--no-pager", "-c", "a=b", "-C", "private directory", "status")]
    [InlineData("diff -- <value> <rev-expr> <ref>", "diff", "--", "--private=path", "-path:part", "HEAD")]
    [InlineData("commit -m -operand", "commit", "-m", "-operand")]
    [InlineData("-", "", "--verify")]
    [InlineData("-")]
    public void GitShape_MapsArgumentsPerRule(string expected, params string[] arguments)
        => Assert.Equal(expected, LaunchLockSiteCapture.GitShape(arguments));

    [Fact]
    public void Preserve_ShapeLines_KeepsMatchingPidOnly()
    {
        const string summary = "LAUNCH_LOCK_SUMMARY pid=42 launches=3";
        const string shape = "LAUNCH_LOCK_BY_SHAPE pid=42 class=A site=Git.Run git=rev-parse shape=rev-parse_<ref> launches=3";
        var output = string.Join('\n', summary, shape.Replace("pid=42", "pid=420", StringComparison.Ordinal), shape);
        AcceptanceLaunchLockSummary.Preserve("unused", output, Path.Combine(root, "lane.trx"), Path.Combine(root, "acceptance"));
        Assert.Equal(new[] { summary, shape }, File.ReadAllLines(Path.Combine(root, "lane.launch-lock-summary.txt")));
    }

    [Fact]
    public void Launches_ByShape_SumsAcrossGatesHonoringTopAndClass()
    {
        WriteAttempt(1,
            "LAUNCH_LOCK_BY_SHAPE pid=42 class=A site=Git.Run git=rev-parse shape=rev-parse_--verify_<rev-expr> launches=5",
            "LAUNCH_LOCK_BY_SHAPE pid=42 class=B site=Git.Run git=rev-parse shape=rev-parse_<ref> launches=8");
        WriteAttempt(2,
            "LAUNCH_LOCK_BY_SHAPE pid=42 class=B site=Git.Run git=rev-parse shape=rev-parse_--verify_<rev-expr> launches=6",
            "LAUNCH_LOCK_BY_SHAPE pid=42 class=B site=Git.Run git=rev-parse shape=rev-parse_<ref> launches=2",
            "LAUNCH_LOCK_BY_SHAPE pid=42 class=A site=Git.Run git=log shape=log_--format=<value> launches=1",
            "LAUNCH_LOCK_BY_SHAPE pid=42 class=A site=Git.Run git=rev-parse shape= launches=50");
        const string verify = "site=Git.Run\tgit=rev-parse\tshape=rev-parse_--verify_<rev-expr>";
        const string reference = "site=Git.Run\tgit=rev-parse\tshape=rev-parse_<ref>";
        const string format = "site=Git.Run\tgit=log\tshape=log_--format=<value>\tlaunches=1";
        const string footer = "attempts=2\tskipped=1";
        Assert.Equal(new[] { verify + "\tlaunches=11", reference + "\tlaunches=10", format, footer }, Report("--by-shape"));
        Assert.Equal(new[] { verify + "\tlaunches=11", footer }, Report("--by-shape", "--top", "1"));
        Assert.Equal(new[] { reference + "\tlaunches=10", footer }, Report("--by-shape", "--top", "1", "--class", "B"));
        Assert.Equal(new[] { verify + "\tlaunches=6", reference + "\tlaunches=2", format, "attempts=1\tskipped=1" },
            Report("--by-shape", "--last", "1"));
    }

    [Fact]
    public void Launches_BySite_SixFieldLogStillParses()
    {
        WriteAttempt(1, "LAUNCH_LOCK_BY_SITE pid=42 class=A site=Git.Run git=status launches=3");
        Assert.Equal(new[] { "site=Git.Run\tgit=status\tlaunches=3", "attempts=1\tskipped=0" }, Report("--by-site"));
        Assert.Equal(new[] { "attempts=1\tskipped=0" }, Report("--by-shape"));
    }

    [Theory]
    [InlineData("--by-site")]
    [InlineData("--by-image")]
    [InlineData("--by-shape")]
    public void Launches_ByShapeConflictingFlags_ReportsUsageWithoutWriting(string flag)
    {
        using var output = new StringWriter();
        var error = Assert.Throws<ArgumentException>(() =>
            CliGateStatsLaunchesCommand.Execute(["gate-stats", "launches", "--by-shape", flag], root, output));
        Assert.Equal(CliCommandHelp.GateStatsUsage, error.Message);
        Assert.Equal("", output.ToString());
    }

    private void WriteAttempt(int day, params string[] lines)
    {
        var folder = Path.Combine(root, "acceptance-gate-attempts", "goal");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder,
            $"attempt-0-202612{day:D2}120000000-00000000000000000000000000000000.lane.launch-lock-summary.txt");
        File.WriteAllLines(path, lines);
    }

    private string[] Report(params string[] flags)
    {
        string[] args = ["gate-stats", "launches", .. flags];
        CliCommandHelp.ThrowIfInvalidFlags(args);
        using var output = new StringWriter();
        CliGateStatsLaunchesCommand.Execute(args, root, output);
        return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith("Whole-attempt launch-lock wait", StringComparison.Ordinal) &&
                           !line.StartsWith("attempt=", StringComparison.Ordinal)).ToArray();
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(root);
}
