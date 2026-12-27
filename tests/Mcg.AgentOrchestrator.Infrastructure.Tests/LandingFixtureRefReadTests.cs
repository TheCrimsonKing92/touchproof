using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class LandingFixtureRefReadTests : IClassFixture<IsolatedDotnetRootFixture>
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void AcceptedCandidateRecordsGitRefsWithOnlyNecessaryLaunches(bool ambiguousMain, int expectedLaunches)
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            if (ambiguousMain)
            {
                var tag = GitCli.RunDirect(repo, "tag", "-a", "main", "-m", "ambiguous fixture ref", "refs/heads/main");
                Assert.True(tag.Succeeded, tag.Error);
                Assert.False(FixtureRefFileReader.TryRead(repo, "main", out _));
            }

            var (setup, launches) = ObserveGitLaunches(
                () => LandingExecutorGitFixture.CreateAcceptedCandidate(repo, "src/accepted.txt"));
            var goal = setup.Goal;
            var worktree = GoalWorktrees.WorktreePath(repo, goal.Id);
            Assert.Empty(MatchingRefReads(launches, worktree, "HEAD"));
            Assert.Equal(expectedLaunches, MatchingRefReads(launches, repo, "main").Count());

            Assert.True(File.Exists(Path.Combine(worktree, ".git")));
            var candidate = ReadFromGit(worktree, "HEAD");
            var main = ReadFromGit(repo, "main");
            Assert.NotEqual(main, candidate);
            if (ambiguousMain)
                Assert.NotEqual(ReadFromGit(repo, "refs/heads/main"), main);
            var entry = Assert.Single(GoalOperationJournal.Read(repo, goal.Id).Entries,
                item => item.AcceptanceOutcome == "passed");
            Assert.Equal(candidate, entry.BranchHeadSha);
            Assert.Equal(main, entry.MainHeadSha);
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    [Fact]
    public void DefaultDeliveryFixtureReadsCandidateBranchAndMainWithoutLaunchingRefReads()
    {
        var (delivery, launches) = ObserveGitLaunches(() => new PullRequestLandingTestFixture());
        using var fixture = delivery;
        var branch = GoalWorktrees.BranchName(fixture.Goal.Id);
        var worktree = GoalWorktrees.WorktreePath(fixture.Repository, fixture.Goal.Id);
        Assert.Empty(MatchingRefReads(launches, worktree, "HEAD"));
        Assert.Empty(MatchingRefReads(launches, fixture.Repository, branch));
        Assert.Empty(MatchingRefReads(launches, fixture.Repository, "main"));

        Assert.NotEqual(fixture.Main, fixture.Candidate);
        Assert.Equal(ReadFromGit(fixture.Repository, branch), fixture.Candidate);
        Assert.Equal(ReadFromGit(fixture.Repository, "main"), fixture.Main);
    }

    [Fact]
    public void DefaultFixtureBuildsGitEquivalentCandidateWithoutCheckoutAddOrCommit()
    {
        const string fileName = "src/delivery.txt";
        var (delivery, launches) = ObserveGitLaunches(() => new PullRequestLandingTestFixture());
        using var fixture = delivery;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var repoPrefix = fixture.Repository + Path.DirectorySeparatorChar;
        Assert.Empty(launches.Where(launch =>
            (launch.WorkingDirectory.Equals(fixture.Repository, comparison) ||
                launch.WorkingDirectory.StartsWith(repoPrefix, comparison)) &&
            launch.Arguments.ElementAtOrDefault(GitCli.HardeningArguments.Count) is "checkout" or "add" or "commit"));

        var branchRef = $"refs/heads/{GoalWorktrees.BranchName(fixture.Goal.Id)}";
        var referenceRepo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            const string referenceBranch = "git-built-candidate";
            LandingExecutorGitFixture.AddGoalBranchCommit(referenceRepo, referenceBranch, fileName, "goal work");
            var expectedContent = ReadGitOutput(referenceRepo, "cat-file", "blob", $"{referenceBranch}:{fileName}");
            Assert.Equal("goal work\n", expectedContent.ReplaceLineEndings("\n"));
            AssertCandidateGitState(fixture.Repository, branchRef, fileName, fixture.Main, expectedContent);
            Assert.Equal(ReadGitOutput(referenceRepo, "rev-parse", $"{referenceBranch}^{{tree}}"),
                ReadGitOutput(fixture.Repository, "rev-parse", $"{branchRef}^{{tree}}"));
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(referenceRepo);
        }
    }

    [Fact]
    public void AcceptedCandidateFallsBackWhenWriterRefusesGitAttributes()
    {
        const string fileName = "src/fallback.txt";
        const string refusedBranch = "refused-candidate";
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            LandingExecutorGitFixture.AppendCommit(repo, ".gitattributes", $"{fileName} text eol=lf");
            var main = ReadGitOutput(repo, "rev-parse", "refs/heads/main").Trim();
            var refusal = Assert.Throws<InvalidDataException>(() =>
                LandingExecutorGitFixture.CreateGoalBranchCommitWithWriter(repo, refusedBranch, fileName, "goal work"));
            Assert.Contains("Git attributes", refusal.Message, StringComparison.Ordinal);
            Assert.Null(new FixtureRepositoryWriter(repo).ReadRef($"refs/heads/{refusedBranch}"));

            var (_, _, goal) = LandingExecutorGitFixture.CreateAcceptedCandidate(repo, fileName);
            var branchRef = $"refs/heads/{GoalWorktrees.BranchName(goal.Id)}";
            AssertCandidateGitState(repo, branchRef, fileName, main, "goal work\n");
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    [Theory]
    [InlineData("HEAD^", true)]
    [InlineData("ambiguous", true)]
    [InlineData("missing-fixture-ref", false)]
    public void DeclinedReadLaunchesGitOnceAndPreservesItsResult(string revision, bool succeeds)
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            var (_, _, goal) = LandingExecutorGitFixture.CreateAcceptedCandidate(repo, "src/candidate.txt");
            var worktree = GoalWorktrees.WorktreePath(repo, goal.Id);
            LandingExecutorGitFixture.AppendCommit(worktree, "src/second.txt", "second fixture commit");
            var branch = GitCli.RunDirect(repo, "branch", "ambiguous", "main");
            Assert.True(branch.Succeeded, branch.Error);
            var tag = GitCli.RunDirect(worktree, "tag", "ambiguous", "HEAD");
            Assert.True(tag.Succeeded, tag.Error);
            Assert.False(FixtureRefFileReader.TryRead(worktree, revision, out _));

            var expected = RunRefReadWithGit(worktree, revision);
            Assert.Equal(succeeds, expected.Succeeded);
            var (actual, launches) = ObserveGitLaunches(() => succeeds
                ? FixtureRefFileReader.Read(worktree, revision)
                : Assert.Throws<InvalidOperationException>(() => FixtureRefFileReader.Read(worktree, revision)).Message);
            Assert.Equal(succeeds ? expected.Output.Trim() : $"git rev-parse {revision} failed: {expected.Error}", actual);
            Assert.Single(launches);
            Assert.Single(MatchingRefReads(launches, worktree, revision));
        }
        finally
        {
            LandingExecutorGitFixture.TryDeleteDirectory(repo);
        }
    }

    private static (T Value, List<GitLaunch> Launches) ObserveGitLaunches<T>(Func<T> action)
    {
        var launches = new List<GitLaunch>();
        var previous = GitCli.StartedInfoObserver;
        GitCli.StartedInfoObserver = (ProcessStartInfo info) =>
        {
            launches.Add(new GitLaunch(info.WorkingDirectory, info.ArgumentList.ToArray()));
            previous?.Invoke(info);
        };
        try
        {
            return (action(), launches);
        }
        finally
        {
            GitCli.StartedInfoObserver = previous;
        }
    }

    private static IEnumerable<GitLaunch> MatchingRefReads(List<GitLaunch> launches, string repo, string revision)
    {
        string[] arguments = [.. GitCli.HardeningArguments, "rev-parse", revision];
        return launches.Where(launch => launch.WorkingDirectory == repo && launch.Arguments.SequenceEqual(arguments));
    }

    private static string ReadFromGit(string repo, string revision)
    {
        var result = RunRefReadWithGit(repo, revision);
        Assert.True(result.Succeeded, result.Error);
        return result.Output.Trim();
    }

    private static void AssertCandidateGitState(string repo, string branchRef, string fileName, string main, string content)
    {
        Assert.Equal(main, ReadGitOutput(repo, "rev-parse", $"{branchRef}^@").Trim());
        Assert.Equal(content, ReadGitOutput(repo, "cat-file", "blob", $"{branchRef}:{fileName}"));
        Assert.Equal(main, ReadGitOutput(repo, "rev-parse", "refs/heads/main").Trim());
        Assert.Equal("refs/heads/main", ReadGitOutput(repo, "symbolic-ref", "HEAD").Trim());
    }

    private static string ReadGitOutput(string repo, params string[] arguments)
    {
        var result = GitCli.RunDirect(repo, arguments);
        Assert.True(result.Succeeded, result.Error);
        return result.Output;
    }

    private static GitCli.GitResult RunRefReadWithGit(string repo, string revision)
    {
        var (result, launches) = ObserveGitLaunches(() => GitCli.RunDirect(repo, "rev-parse", revision));
        Assert.Single(launches);
        Assert.Single(MatchingRefReads(launches, repo, revision));
        return result;
    }

    private sealed record GitLaunch(string WorkingDirectory, string[] Arguments);
}
