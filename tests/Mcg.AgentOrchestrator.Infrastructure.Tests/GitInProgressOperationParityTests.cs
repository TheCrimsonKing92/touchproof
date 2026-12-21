using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Fixture = GitRefFileResolverParityTests.Fixture;
using static GoalRepositoryWorktreeProvisionerFixtureSeedTests;

// Parallel-safe: each case owns its repositories and passes any environment override per call.
public sealed class GitInProgressOperationParityTests
{
    private static readonly string[] MarkerNames =
        ["MERGE_HEAD", "REVERT_HEAD", "CHERRY_PICK_HEAD", "sequencer", "rebase-merge", "rebase-apply"];

    [Theory]
    [InlineData("main")]
    [InlineData("linked")]
    [InlineData("bare-linked")]
    public void MarkerPaths_AbsentAndPresent_MatchGitWithoutFallback(string layout)
    {
        using var fixture = new Fixture();
        var checkout = CreateCheckout(fixture, layout);
        static string UnexpectedFallback(string _, string[] arguments) =>
            throw new InvalidOperationException("In-process path proof declined: " + string.Join(' ', arguments));

        foreach (var (name, index) in MarkerNames.Select((name, index) => (name, index)))
        {
            var expected = Git(checkout, "rev-parse", "--path-format=absolute", "--git-path", name);
            Assert.False(Path.Exists(expected));
            Assert.Equal(expected,
                GitInProgressOperationProbe.MarkerPaths(checkout, UnexpectedFallback, _ => null).ElementAt(index));
            Assert.False(GitInProgressOperationProbe.IsInProgress(checkout, UnexpectedFallback, _ => null));

            var directoryMarker = name is "sequencer" or "rebase-merge" or "rebase-apply";
            if (directoryMarker) Directory.CreateDirectory(expected);
            else File.WriteAllText(expected, Git(checkout, "rev-parse", "HEAD") + "\n");
            try
            {
                Assert.Equal(expected, Git(checkout, "rev-parse", "--path-format=absolute", "--git-path", name));
                Assert.Equal(expected,
                    GitInProgressOperationProbe.MarkerPaths(checkout, UnexpectedFallback, _ => null).ElementAt(index));
                Assert.True(GitInProgressOperationProbe.IsInProgress(checkout, UnexpectedFallback, _ => null));
            }
            finally
            {
                if (directoryMarker) Directory.Delete(expected);
                else File.Delete(expected);
            }
        }
    }

    [Theory]
    [InlineData("GIT_DIR")]
    [InlineData("GIT_COMMON_DIR")]
    public void MarkerPaths_GitEnvironmentOverride_RunsAllSixOriginalProbes(string name)
    {
        using var fixture = new Fixture();
        var overrides = new Dictionary<string, string> { [name] = Path.Combine(fixture.Repo, ".git") };
        var received = new List<string>();
        var launches = new GitLaunches();
        using (launches)
        {
            Assert.False(GitInProgressOperationProbe.IsInProgress(fixture.Repo, (directory, arguments) =>
            {
                Assert.Equal(fixture.Repo, directory);
                received.Add(string.Join(' ', arguments));
                var result = GitCli.RunDirect(directory, null, overrides, arguments);
                Assert.True(result.Succeeded, result.Error);
                return result.Output.TrimEnd('\r', '\n');
            }, key => GitPathQuery.EnvironmentValue(overrides, key)));
        }
        Assert.Equal(MarkerNames.Select(marker => "rev-parse --path-format=absolute --git-path " + marker), received);
        Assert.Equal(Enumerable.Repeat("rev-parse", 6), launches.Commands);
    }

    [Fact]
    public void WorkTreeConfig_ScannerStillDeclinesTrustCtime()
    {
        using var fixture = new Fixture();
        var config = Path.Combine(fixture.Repo, ".git", "config");
        Assert.True(GitRevisionReader.HasConclusiveWorkTreeConfig(config, out _));
        fixture.Git("config", "core.trustctime", "false");
        Assert.False(GitRevisionReader.HasConclusiveWorkTreeConfig(config, out _));
        Assert.False(GitRevisionReader.TryConfirmWorkTree(fixture.Repo, _ => null));
    }

    [Theory]
    [InlineData("core.trustctime", "maybe")]
    [InlineData("core.bare", "true")]
    public void MarkerPaths_UnprovedConfig_DoesNotUseInProcessPaths(string key, string value)
    {
        using var fixture = new Fixture();
        fixture.Git("config", key, value);
        var requested = new List<string>();
        Assert.False(GitInProgressOperationProbe.IsInProgress(fixture.Repo, (_, arguments) =>
        {
            requested.Add(string.Join(' ', arguments));
            return Path.Combine(fixture.Root, arguments[^1]);
        }, _ => null));
        Assert.Equal(MarkerNames.Select(name => "rev-parse --path-format=absolute --git-path " + name), requested);
    }

    private static string CreateCheckout(Fixture fixture, string layout)
    {
        if (layout == "main") return fixture.Repo;
        var checkout = Path.Combine(fixture.Root, "linked");
        if (layout == "linked")
            fixture.Git("worktree", "add", "--detach", checkout);
        else
        {
            var bare = Path.Combine(fixture.Root, "bare.git");
            fixture.Git("init", "--bare", bare);
            fixture.Git("push", bare, "HEAD:refs/heads/fixture-main");
            Git(bare, "worktree", "add", "--detach", checkout, "refs/heads/fixture-main");
        }
        return checkout;
    }

    private static string Git(string checkout, params string[] arguments)
    {
        var result = GitCli.RunDirect(checkout, arguments);
        Assert.True(result.Succeeded, result.Error);
        return result.Output.TrimEnd('\r', '\n');
    }
}
