using Mcg.AgentOrchestrator.Infrastructure;
using static GoalRepositoryWorktreeProvisionerFixtureSeedTests;
using static GitMetadataLookupFixture;

public sealed class GitMetadataLookupTrustCtimeParityTests
{
    private static readonly string[][] Reads =
    [
        ["rev-parse", "HEAD"],
        ["rev-parse", "main"],
        ["rev-parse", "refs/heads/main"],
        ["rev-parse", "HEAD^{tree}"],
        ["rev-parse", "--verify", "HEAD"],
        ["rev-parse", "--show-toplevel"],
        ["symbolic-ref", "--quiet", "--short", "HEAD"],
        ["symbolic-ref", "-q", "HEAD"]
    ];

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    [InlineData("0")]
    public void TrustCtimeBoolean_MetadataReads_MatchGitInProcess(string value)
    {
        WithConfig(value, false, repo =>
        {
            foreach (var directory in new[] { repo.Main, repo.Linked })
                foreach (var arguments in Reads)
                    AssertAnswered(directory, arguments);
        });
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    [InlineData("0")]
    public void TrustCtimeBoolean_RunThroughGitCli_LaunchesNoGit(string value)
    {
        WithConfig(value, false, repo =>
        {
            foreach (var directory in new[] { repo.Main, repo.Linked })
            {
                AssertNoLaunches([directory], Reads);
                using var control = new GitLaunches();
                GitCli.Run(directory, "status", "--porcelain");
                Assert.Equal("status", Assert.Single(control.Commands));
            }
        });
    }

    [Theory]
    [InlineData("maybe", false)]
    [InlineData("false", true)]
    public void UnprovenTrustCtimeConfig_FallsBackToOneGitLaunch(string value, bool checkStat)
    {
        WithConfig(value, checkStat, repo =>
        {
            foreach (var directory in new[] { repo.Main, repo.Linked })
            foreach (var arguments in new[] { Reads[0], Reads[^1] })
            {
                var expected = GitCli.RunDirect(directory, arguments);
                Assert.False(GitMetadataLookup.TryAnswerRead(directory, arguments, Environment.GetEnvironmentVariable, out _));
                using var launches = new GitLaunches();
                EqualBytes(expected, GitMetadataLookup.Run(directory, arguments, GitCli.Run));
                Assert.Equal(arguments[0], Assert.Single(launches.Commands));
            }
        });
    }

    [Fact]
    public void TrustCtimeFalse_DefaultProof_StillDeclines()
    {
        WithConfig("false", false, repo =>
        {
            var config = Path.Combine(repo.Main, ".git", "config");
            Assert.False(GitRevisionReader.HasConclusiveWorkTreeConfig(config, out _));
            Assert.False(GitRevisionReader.TryConfirmWorkTree(repo.Main, _ => null));
        });
    }

    [Fact]
    public void AcceptanceGateFixture_GateReads_ServedInProcess()
    {
        using var fixture = new MultiRepositoryAcceptanceGateFixture();
        string[] directories = [fixture.Repositories.Home.CheckoutPath, fixture.Repositories.Crosswalk.CheckoutPath,
            fixture.HomeWorktree, fixture.SecondaryWorktree];
        foreach (var directory in directories)
            foreach (var revision in new[] { "HEAD", "HEAD^{tree}", "main" })
                AssertAnswered(directory, ["rev-parse", revision]);

        AssertNoLaunches(directories, Reads[5..]);
    }

    private static void AssertAnswered(string directory, string[] arguments)
    {
        var expected = GitCli.RunDirect(directory, arguments);
        Assert.True(expected.Succeeded, expected.Error);
        Assert.True(GitMetadataLookup.TryAnswerRead(directory, arguments, Environment.GetEnvironmentVariable, out var answer),
            $"{directory} {string.Join(" ", arguments)}");
        EqualBytes(expected, new GitCli.GitResult(answer.ExitCode, answer.Output, answer.Error));
    }

    private static void AssertNoLaunches(string[] directories, string[][] forms)
    {
        var reads = (from directory in directories
                     from arguments in forms
                     select (directory, arguments, expected: GitCli.RunDirect(directory, arguments))).ToArray();
        using var launches = new GitLaunches();
        foreach (var (directory, arguments, expected) in reads)
        {
            Assert.True(expected.Succeeded, expected.Error);
            EqualBytes(expected, GitMetadataLookup.Run(directory, arguments, GitCli.Run));
        }
        Assert.Empty(launches.Commands);
    }

    private static void WithConfig(string value, bool checkStat, Action<GitMetadataLookupFixture> assertions)
    {
        using var repo = new GitMetadataLookupFixture();
        var path = Path.Combine(repo.Main, ".git", "config");
        var original = File.ReadAllBytes(path);
        try
        {
            File.AppendAllText(path, $"\n[core]\n\ttrustctime = {value}\n" + (checkStat ? "\tcheckstat = minimal\n" : ""));
            assertions(repo);
        }
        finally
        {
            File.WriteAllBytes(path, original);
        }
    }
}
