using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its temp directory and reads only this class's launch rows.
public sealed class GitLaunchSubcommandAttributionTests : IDisposable
{
    private const string ProbeSite = "InfrastructureTestSupport.RunGitProbeWithOwnedFileCapture";
    private const string DigestSite = "WorktreeTreeDigest.RunProcess";
    private static readonly string ClassKey = typeof(GitLaunchSubcommandAttributionTests).FullName!;
    private static LaunchLockAttribution Attribution => LaunchLockTelemetry.Attribution;
    private readonly string root = InfrastructureTestSupport.CreateTempDirectory();

    [Fact]
    public void FixtureProbe_ConfigPair_RecordsRevParseAtProbeSite()
    {
        if (!OperatingSystem.IsWindows()) return;

        var head = SeedEmptyCommit();
        var before = SiteCounts();
        var result = InfrastructureTestSupport.RunGitProbe(root, ["-c", "core.autocrlf=false", "rev-parse", "HEAD"],
            beforeOwnedExitObservation: _ => { });

        Assert.True(result.Succeeded, result.StandardError);
        Assert.Equal(head, result.StandardOutput.Trim());
        var row = Assert.Single(LaunchesSince(before));
        Assert.Equal(new LaunchLockSite(ProbeSite, "rev-parse"), row.Site);
        Assert.Equal(1L, row.Launches);
        var formattedRows = LaunchLockSiteFormatter.FormatBySite(
            Attribution.Snapshot().Where(row => row.Key == ClassKey).ToArray(), Attribution.SiteSnapshot(), 42);
        Assert.Contains(formattedRows, line => line.Contains($" site={ProbeSite} git=rev-parse ", StringComparison.Ordinal));
    }

    [Fact]
    public void WorktreeDigest_RecordsSubcommandForEveryGitLaunch()
    {
        if (!OperatingSystem.IsWindows()) return;

        // With no on-disk index, the worktree scanner cannot complete the digest without Git.
        SeedEmptyCommit();
        var before = SiteCounts();
        var gitImagesBefore = GitImageCount();

        Assert.True(WorktreeTreeDigest.TryCompute(root, out _, out var reason), reason);

        var launches = LaunchesSince(before);
        Assert.NotEmpty(launches);
        Assert.Equal(GitImageCount() - gitImagesBefore, launches.Sum(row => row.Launches));
        Assert.All(launches, row =>
        {
            Assert.Equal(DigestSite, row.Site.Site);
            Assert.Contains(row.Site.Git, new[] { "rev-parse", "read-tree", "add", "write-tree", "status", "ls-tree" });
        });
    }

    [Fact]
    public void NonGitLaunches_RecordDashInsideGitLaunchScope()
    {
        if (!OperatingSystem.IsWindows()) return;

        var before = SiteCounts();
        var (gitExecutable, _) = InfrastructureTestSupport.CapturePreparedGitEnvironment();
        var gitMetadata = new ProcessStartInfo(gitExecutable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "status" }
        };
        using (LaunchLockSiteCapture.BeginLaunch(gitMetadata))
        {
            var probeStart = CommandInterpreter(redirectOutput: false);
            var probe = InfrastructureTestSupport.RunGitProbeWithOwnedFileCapture(probeStart, root,
                "cmd.exe /d /c exit 0", "test fixture", null, null, string.Empty);
            Assert.True(probe.Succeeded, probe.StandardError);

            var digest = WorktreeTreeDigest.RunProcess(CommandInterpreter(redirectOutput: true),
                60_000, PipeDrain.DefaultTimeoutMilliseconds);
            Assert.False(digest.TimedOut, "The command interpreter did not exit and drain its pipes.");
            Assert.Equal(0, digest.ExitCode);

            Assert.Equal("status", LaunchLockSiteCapture.Capture(LaunchLockEntryPoint.Start).Git);
        }

        var launches = LaunchesSince(before);
        Assert.Equal(2, launches.Length);
        Assert.All(launches, row => Assert.Equal(1L, row.Launches));
        Assert.Contains(launches, row => row.Site == new LaunchLockSite(ProbeSite, "-"));
        Assert.Contains(launches, row => row.Site == new LaunchLockSite(DigestSite, "-"));
    }

    [Theory]
    [InlineData("git", true, true)]
    [InlineData("/opt/git/bin/git", true, true)]
    [InlineData("git.exe", false, true)]
    [InlineData("\"C:\\Program Files\\Git\\mingw64\\bin\\GIT.EXE\"", false, true)]
    [InlineData("git.cmd", false, false)]
    [InlineData("legit.exe", false, false)]
    [InlineData("git-lfs.exe", false, false)]
    [InlineData("cmd.exe", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void GitExecutableIdentity_MatchesGitLeafName(string? fileName, bool expectedOnUnix, bool expectedOnWindows)
        => Assert.Equal(OperatingSystem.IsWindows() ? expectedOnWindows : expectedOnUnix,
            LaunchLockSiteCapture.IsGitExecutable(fileName));

    private ProcessStartInfo CommandInterpreter(bool redirectOutput) => new(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
    {
        WorkingDirectory = root,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = redirectOutput,
        RedirectStandardError = redirectOutput,
        ArgumentList = { "/d", "/c", "exit", "0" }
    };

    private string SeedEmptyCommit()
    {
        var writer = new FixtureRepositoryWriter(root);
        writer.Initialize();
        var identity = new FixtureRepositoryWriter.Identity("Launch fixture", "fixture@example.test", DateTimeOffset.UnixEpoch);
        var head = writer.WriteSnapshot(new Dictionary<string, byte[]>(), [], "seed", identity);
        writer.WriteRef("refs/heads/main", head);
        return head;
    }

    private static Dictionary<LaunchLockSite, long> SiteCounts() => Attribution.SiteSnapshot()
        .Where(row => row.Key == ClassKey).ToDictionary(row => row.Site, row => row.Launches);

    private static LaunchLockSiteSnapshot[] LaunchesSince(Dictionary<LaunchLockSite, long> before) => Attribution.SiteSnapshot()
        .Where(row => row.Key == ClassKey)
        .Select(row => row with { Launches = row.Launches - before.GetValueOrDefault(row.Site) })
        .Where(row => row.Launches > 0)
        .ToArray();

    private static long GitImageCount() => Attribution.ImageSnapshot().GetValueOrDefault(ClassKey)?[0] ?? 0;

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(root);
}
