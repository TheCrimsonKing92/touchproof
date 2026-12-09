using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static GitWorkspaceLaunchFixture;

public sealed class SoloRepairInProcessRevisionReaderTests
{
    [Fact]
    public void ReadsGoalWorktreeHeadAndMainWithoutLaunchingGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var (repo, goalId, worktree) = CreateGoalWorktree(fixture);
        var expected = ReadGitPair(worktree);
        Assert.NotEqual(expected.BranchRevision, expected.MainRevision);

        using var launches = new Recording();
        var actual = SoloRepairInProcessRevisionReader.TryReadGoalPair(repo, "main", goalId);
        Assert.Equal(0, launches.Close([]));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void UnanswerableRevisionYieldsNullPairWithoutLaunchingGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var (repo, goalId, worktree) = CreateGoalWorktree(fixture);
        var expected = ReadGitPair(worktree);
        File.WriteAllText(Path.Combine(CommonDirectory(worktree), "packed-refs.lock"), "");
        Assert.False(GitMetadataLookup.TryAnswerRead(worktree, ["rev-parse", "HEAD"],
            Environment.GetEnvironmentVariable, out _));
        Assert.Equal(expected, ReadGitPair(worktree));

        using var launches = new Recording();
        var actual = SoloRepairInProcessRevisionReader.TryReadGoalPair(repo, "main", goalId);
        Assert.Equal(0, launches.Close([]));
        Assert.Null(actual);
    }

    [Fact]
    public void MissingIntegrationPreservesGoalHeadWithoutLaunchingGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var (repo, goalId, worktree) = CreateGoalWorktree(fixture);
        var expectedHead = Git(worktree, "rev-parse", "HEAD");
        Git(repo, "branch", "-m", "main", "saved-main");

        using var launches = new Recording();
        var (branch, main) = SoloRepairInProcessRevisionReader.ReadGoalRevisions(repo, "main", goalId);
        var pair = SoloRepairInProcessRevisionReader.TryReadGoalPair(repo, "main", goalId);
        Assert.Equal(0, launches.Close([]));
        Assert.Equal(expectedHead, branch);
        Assert.Null(main);
        Assert.Null(pair);
    }

    [Fact]
    public void PackedMainCommitStillResolvesWithoutLaunchingGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var (repo, goalId, worktree) = CreateGoalWorktree(fixture);
        Git(repo, "repack", "-adq");
        Git(repo, "prune-packed");
        var expected = ReadGitPair(worktree);
        Assert.False(GitMetadataLookup.TryAnswerRead(worktree, ["rev-parse", "main^{commit}"],
            Environment.GetEnvironmentVariable, out _));

        using var launches = new Recording();
        var actual = SoloRepairInProcessRevisionReader.TryReadGoalPair(repo, "main", goalId);
        Assert.Equal(0, launches.Close([]));
        Assert.Equal(expected, actual);
    }

    private static (string Repo, GoalId GoalId, string Worktree) CreateGoalWorktree(GitWorkspaceLaunchFixture fixture)
    {
        var repo = fixture.CreateRepository();
        var goalId = GoalId.New();
        var worktree = GoalWorktrees.Ensure(repo, goalId);
        Git(worktree, "-c", "user.name=Launch Tests", "-c", "user.email=launch@example.test",
            "-c", "commit.gpgSign=false", "-c", "core.hooksPath=" + Path.Combine(fixture.Root, "no-hooks"),
            "commit", "--allow-empty", "-m", "advance goal");
        return (repo, goalId, worktree);
    }

    private static GateReadyCandidateRevisionPair ReadGitPair(string worktree) =>
        new(Git(worktree, "rev-parse", "HEAD"), Git(worktree, "rev-parse", "main^{commit}"));
}
