using Mcg.AgentOrchestrator.Infrastructure;
using static GitWorkspaceLaunchFixture;

[Collection(TestCollections.CliProcessEnvironment)]
public sealed class DispatchWorktreeRevisionParityTests
{
    [Fact]
    public void TryReadHead_MissingDirectoryReturnsNullWithoutLaunchingGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var directory = Path.Combine(fixture.Root, "missing");

        using var recording = new Recording();
        var actual = DispatchWorktreeRevision.TryReadHead(directory);

        Assert.Equal(0, recording.Close());
        Assert.Null(actual);
    }

    [Fact]
    public void TryReadHead_DetachedHeadReturnsFullIdInProcess()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var repo = fixture.CreateRepository();
        var head = Git(repo, "rev-parse", "refs/heads/main");
        Git(repo, "switch", "--detach", head);

        AssertParity(repo, head, expectFallback: false);
    }

    [Theory]
    [InlineData("C", false)]
    [InlineData(null, true)]
    public void TryReadHead_UnbornHeadMatchesGitUnderCurrentLocale(string? locale, bool expectFallback)
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        Git(fixture.Root, "init", "--initial-branch=main", "--template=");

        WithEnvironmentVariable("LC_ALL", locale, () => AssertParity(fixture.Root, null, expectFallback));
    }

    [Fact]
    public void TryReadHead_PackedBranchReturnsFullIdInProcess()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var repo = fixture.CreateRepository();
        var head = Git(repo, "rev-parse", "refs/heads/main");
        Git(repo, "pack-refs", "--all");
        Assert.False(File.Exists(Path.Combine(repo, ".git", "refs", "heads", "main")));

        AssertParity(repo, head, expectFallback: false);
    }

    [Fact]
    public void TryReadHead_BranchAndHeadNamesAlsoExistAsPathsReturnsFullIdInProcess()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var repo = fixture.CreateRepository();
        Git(repo, "switch", "-c", "docs");
        var head = Git(repo, "rev-parse", "refs/heads/docs");
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        File.WriteAllText(Path.Combine(repo, "HEAD"), "worktree file\n");

        AssertParity(repo, head, expectFallback: false);
    }

    [Fact]
    public void TryReadHead_BrokenRefReturnsNullThroughGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var repo = fixture.CreateRepository();
        File.WriteAllText(Path.Combine(repo, ".git", "refs", "heads", "main"), "broken ref\n");

        WithEnvironmentVariable("LC_ALL", "C", () => AssertParity(repo, null, expectFallback: true));
    }

    [Fact]
    public void TryReadHead_GitDirectoryOverrideReturnsOtherRepositoryHeadThroughGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var repo = fixture.CreateRepository();
        var other = fixture.CreateRepository("other");
        var otherHead = CommitHead(fixture, other, "override head");
        Assert.NotEqual(Git(repo, "rev-parse", "refs/heads/main"), otherHead);

        WithEnvironmentVariable("GIT_DIR", Path.Combine(other, ".git"),
            () => AssertParity(repo, otherHead, expectFallback: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryReadHead_LinkedWorktreeReturnsFullIdInProcess(bool onBranch)
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var repo = fixture.CreateRepository();
        var linked = fixture.AddLinkedWorktree(repo);
        if (onBranch)
            Git(linked, "switch", "-c", "linked");
        var head = CommitHead(fixture, linked, "linked head");
        Assert.NotEqual(Git(repo, "rev-parse", "refs/heads/main"), head);

        AssertParity(linked, head, expectFallback: false);
    }

    [Fact]
    public void TryReadHead_AbbreviatedHeadDefersToGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var repo = fixture.CreateRepository();
        var head = Git(repo, "rev-parse", "refs/heads/main");
        File.WriteAllText(Path.Combine(repo, ".git", "HEAD"), head[..7] + "\n");

        AssertParity(repo, null, expectFallback: true);
    }

    [Fact]
    public void TryReadHead_AmbiguousHeadDefersToGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var repo = fixture.CreateRepository();
        var head = Git(repo, "rev-parse", "refs/heads/main");
        var tree = Git(repo, "rev-parse", "HEAD^{tree}");
        Git(repo, "update-ref", "refs/tags/HEAD", tree);

        AssertParity(repo, head, expectFallback: true);
    }

    private static string CommitHead(GitWorkspaceLaunchFixture fixture, string directory, string message)
    {
        Git(directory, "-c", "user.name=Launch Tests", "-c", "user.email=launch@example.test",
            "-c", "commit.gpgSign=false", "-c", "core.hooksPath=" + Path.Combine(fixture.Root, "no-hooks"),
            "commit", "--allow-empty", "-m", message);
        return Git(directory, "rev-parse", "HEAD");
    }

    private static void AssertParity(string directory, string? expectedHead, bool expectFallback)
    {
        var oracle = GitCli.RunDirect(directory, "rev-parse", "HEAD");
        Assert.True(oracle.ProcessStarted, oracle.Error);
        Assert.False(oracle.DrainTimedOut);
        var oracleHead = oracle.Succeeded ? oracle.Output.Trim() : null;
        Assert.Equal(expectedHead, oracleHead);

        using var recording = new Recording();
        var actual = DispatchWorktreeRevision.TryReadHead(directory);

        if (expectFallback)
        {
            Assert.Equal(1, recording.Close("rev-parse"));
            Assert.Equal(new[] { "rev-parse", "HEAD" }, Assert.Single(recording.Arguments));
        }
        else
        {
            Assert.Equal(0, recording.Close());
        }

        Assert.Equal(oracleHead, actual);
        if (actual is not null)
            Assert.Matches("^(?:[0-9a-f]{40}|[0-9a-f]{64})$", actual);
    }

    private static void WithEnvironmentVariable(string name, string? value, Action action)
    {
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, value);
            action();
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
            Assert.Equal(previous, Environment.GetEnvironmentVariable(name));
        }
    }
}
