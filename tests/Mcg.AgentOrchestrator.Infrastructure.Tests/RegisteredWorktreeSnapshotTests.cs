using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static FixtureGitLaunchBudget;

// Parallel-safe: each fact owns its repositories and measures only synchronous starts on its thread.
public sealed class RegisteredWorktreeSnapshotTests
{
    [Fact]
    public void LandingCopies_RebindBothLinksAndKeepFilesRefsAndRecipePrivate()
    {
        using var template = new WorktreeSetupTemplate();
        using var first = new PullRequestLandingTestFixture(template);
        using var second = MeasureAdds(() => new PullRequestLandingTestFixture(template), 0);
        var firstTree = CheckCopy(first);
        var secondTree = CheckCopy(second);
        Assert.Equal(first.Candidate, second.Candidate);
        Assert.Equal(first.Main, second.Main);

        File.AppendAllText(Path.Combine(firstTree, "src/delivery.txt"), "private edit");
        AdditiveConflictGitFixture.Commit(firstTree, "Only in the first copy");
        Assert.NotEqual(first.Candidate, Git(firstTree, "rev-parse", "HEAD"));
        Assert.Equal("goal work", File.ReadAllText(Path.Combine(secondTree, "src/delivery.txt")).Trim());
        Assert.Equal(second.Candidate, Git(secondTree, "rev-parse", "HEAD"));

        // A fresh copy also detects mutations that reached the recipe.
        File.Delete(Path.Combine(secondTree, "src/delivery.txt"));
        using var third = new PullRequestLandingTestFixture(template);
        var thirdTree = CheckCopy(third);
        Assert.Equal(first.Candidate, third.Candidate);
        Assert.Equal("goal work", File.ReadAllText(Path.Combine(thirdTree, "src/delivery.txt")).Trim());
    }

    private static string CheckCopy(PullRequestLandingTestFixture fixture)
    {
        var repo = fixture.Repository;
        var goal = fixture.Goal.Id;
        var tree = GoalWorktrees.WorktreePath(repo, goal);
        // Git applies checkout line-ending conversion when comparing delivery.txt
        // with the index. The in-process status probe compares raw bytes.
        using (InProcessGitFunnel.Observe(realOnly: true))
            AssertWorktree(repo, tree, goal, fixture.Candidate);
        var registration = Path.Combine(repo, ".git", "worktrees", Path.GetFileName(tree));
        Assert.Equal(registration, new FixtureRepositoryWriter(tree).GitDirectory);
        Assert.Equal(Path.Combine(tree, ".git"),
            FixtureRepositoryWriter.ReadDirectoryPointer(Path.Combine(registration, "gitdir")));
        Assert.Equal(Path.Combine(repo, ".git"), new FixtureRepositoryWriter(tree).CommonDirectory);
        var listed = Git(repo, "worktree", "list", "--porcelain").Split('\n')
            .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(line => Path.GetFullPath(line[9..].TrimEnd('\r'))).ToArray();
        Assert.Collection(listed,
            main => Assert.Equal(Path.GetFullPath(repo), main),
            linked => Assert.Equal(Path.GetFullPath(tree), linked));
        Assert.Equal(fixture.Main, Git(repo, "rev-parse", "main"));
        Assert.Contains(GoalOperationJournal.Read(repo, goal).Entries,
            entry => entry.HasCandidate(fixture.Candidate, fixture.Main));
        return tree;
    }

    [Fact]
    public void Landing_WarmTemplateSkipsAddAndUntemplatedCandidateLaunchesIt()
    {
        using var template = new WorktreeSetupTemplate();
        using var warm = new PullRequestLandingTestFixture(template);
        using var copy = MeasureAdds(() => new PullRequestLandingTestFixture(template), 0);
        using var fallback = MeasureAdds(() => new PullRequestLandingTestFixture(), 1);
        CheckCopy(copy);
        CheckCopy(fallback);
        Assert.Equal(fallback.Main, copy.Main);
    }

    [Fact]
    public void ChangedRepository_DeclinesBeforeRegistrationAndEnsureCreatesWorkingCheckout()
    {
        var repo = LandingExecutorGitFixture.CreateGitRepository();
        try
        {
            using var template = new WorktreeSetupTemplate();
            var goal = GoalId.New();
            var key = template.AddLandingCandidate(repo, goal);
            File.WriteAllText(Path.Combine(repo, ".git", "info", "attributes"), "*.txt -text\n");
            Assert.False(RegisteredWorktreeSnapshot.TryInstallLanding(repo, goal, key));
            Assert.False(Directory.Exists(Path.Combine(repo, ".git", "worktrees")));
            var tree = MeasureAdds(() => GoalWorktrees.Ensure(repo, goal), 1);
            AssertWorktree(repo, tree, goal, Git(repo, "rev-parse", GoalWorktrees.BranchName(goal)));
            Assert.Equal("goal work", File.ReadAllText(Path.Combine(tree, "src/delivery.txt")).Trim());
        }
        finally { LandingExecutorGitFixture.TryDeleteDirectory(repo); }
    }

    [Fact]
    public void Additive_WarmDefaultSavesTwoProbesAndAttributesStillCreateAWorktree()
    {
        using var warm = new AdditiveConflictGitFixture();
        using var copy = MeasureAdds(() => new AdditiveConflictGitFixture(), 0, maximumProbes: 6 - 2);
        AssertWorktree(copy.Repository, copy.Worktree, copy.GoalId, copy.OriginalHead);
        using var fallback = MeasureAdds(() => new AdditiveConflictGitFixture(attributes: "*.cs text\n"), 1);
        AssertWorktree(fallback.Repository, fallback.Worktree, fallback.GoalId, fallback.OriginalHead);
    }

    private static T MeasureAdds<T>(Func<T> create, int expected, int? maximumProbes = null)
    {
        var thread = Environment.CurrentManagedThreadId;
        var adds = 0;
        using var preserve = InProcessGitFunnel.PreserveCensusLaunches();
        using var observer = FixtureGitLaunchBudget.ObserveThreadStarts(start =>
        {
            if (Environment.CurrentManagedThreadId != thread) return;
            var args = start.ArgumentList.Skip(GitCli.HardeningArguments.Count).ToArray();
            if (GitCli.SubcommandKey(args) == "worktree add") adds++;
        });
        using var probes = maximumProbes.HasValue ? InfrastructureTestSupport.CountGitProbeLaunches() : null;
        var value = create();
        try
        {
            Assert.Equal(expected, adds);
            if (maximumProbes is int limit) Assert.InRange(probes!.Count, 0, limit);
            return value;
        }
        catch
        {
            (value as IDisposable)?.Dispose();
            throw;
        }
    }
}
