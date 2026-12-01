using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

[Collection(TestCollections.ProcessSpawning)]
public sealed class GoalWorktreeIsolatedDotnetTestsBranchObjectReaderShallowParity
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnrelatedShallowHistory_MatchesGitWithoutFallback(bool equivalent)
    {
        using var repo = new Repository();
        var goal = VerifiedGoal();
        var branch = GoalWorktrees.BranchName(goal.Id);
        var (seed, main, tip) = PrepareDivergence(repo, branch, equivalent);
        var tree = Resolve(repo, seed + "^{tree}");
        var orphan = WriteCommit(repo, tree, 1, "orphan");
        var boundary = WriteCommit(repo, tree, 2, "shallow orphan", orphan);
        repo.Run("branch", "unrelated", boundary);
        AssertHasParent(repo, boundary, orphan);
        File.WriteAllText(ShallowPath(repo), equivalent ? $"{boundary}\n" : $"{boundary}\r\n{boundary.ToUpperInvariant()}");

        var expected = equivalent ? GoalBranchContentState.EquivalentToMain : GoalBranchContentState.AbsentFromMain;
        Assert.Equal(seed, Assert.Single(GitMergeBases(repo, main, tip)));
        AssertReaderMatchesGit(repo, main, branch, tip, seed, expected);

        using var index = GoalGitFactIndex.Build(repo.Root, "main");
        Assert.Equal(expected, index.BuildGoalBranchFacts(goal).ContentState);
        Assert.Equal(0, index.TreeContentFallbackCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShallowBoundaryInComparedHistory_MatchesGit(bool boundaryIsShared)
    {
        using var repo = new Repository();
        var seed = Resolve(repo, "HEAD");
        repo.Run("switch", "-c", "main");
        repo.Commit("boundary");
        var boundary = Resolve(repo, "HEAD");
        repo.Commit("main-work");
        var main = Resolve(repo, "HEAD");
        const string branch = "goal/fixture";
        repo.Run("switch", "-c", branch, boundaryIsShared ? boundary : seed);
        repo.Commit("branch-work");
        var tip = Resolve(repo, "HEAD");
        AssertHasParent(repo, boundary, seed);
        Assert.Equal(boundaryIsShared ? boundary : seed, Assert.Single(GitMergeBases(repo, main, tip)));

        File.WriteAllText(ShallowPath(repo), $"{boundary}\n");

        var bases = GitMergeBases(repo, main, tip);
        if (boundaryIsShared) Assert.Equal(boundary, Assert.Single(bases));
        else Assert.Empty(bases);
        AssertReaderMatchesGit(repo, main, branch, tip, boundaryIsShared ? boundary : null,
            boundaryIsShared ? GoalBranchContentState.AbsentFromMain : GoalBranchContentState.Inconclusive);
    }

    [Fact]
    public void ShallowBoundary_StopsCandidateReductionAcrossSkewedDates()
    {
        using var repo = new Repository();
        var tree = Resolve(repo, "HEAD^{tree}");
        // Paint visits olderAncestor first by date. Both candidates are common before
        // the boundary propagates staleness, so the reader must walk it during reduction.
        var olderAncestor = WriteCommit(repo, tree, 3, "ancestor");
        var boundary = WriteCommit(repo, tree, 1, "boundary", olderAncestor);
        var descendant = WriteCommit(repo, tree, 2, "descendant", boundary);
        var main = WriteCommit(repo, tree, 4, "main tip", descendant, olderAncestor);
        var tip = WriteCommit(repo, tree, 5, "branch tip", olderAncestor, descendant);
        AssertHasParent(repo, boundary, olderAncestor);
        Assert.Equal(descendant, Assert.Single(GitMergeBases(repo, main, tip)));
        using var unshallowReader = new GoalBranchObjectReader(repo.Root);
        Assert.Equal(descendant, unshallowReader.FindUniqueMergeBase(main, tip));

        File.WriteAllText(ShallowPath(repo), $"{boundary}\n");

        Assert.Equal(new[] { olderAncestor, descendant }.Order(StringComparer.Ordinal),
            GitMergeBases(repo, main, tip).Order(StringComparer.Ordinal));
        AssertReaderMatchesGit(repo, main, "goal/fixture", tip, null, GoalBranchContentState.Inconclusive);
        Assert.Equal(descendant, unshallowReader.FindUniqueMergeBase(main, tip));
    }

    [Theory]
    [InlineData("grafts")]
    [InlineData("{short}\n")]
    [InlineData("{id}\n\n{id}\n")]
    [InlineData(" {id}\n")]
    [InlineData("{id} \n")]
    [InlineData("# comment\n")]
    [InlineData("{id}0123456789abcdef01234567\n")]
    [InlineData("{id}\ngarbage\n")]
    [InlineData("{id}\r")]
    public void UnsupportedHistory_UsesAndCountsGitFallback(string input)
    {
        using var repo = new Repository();
        var goal = VerifiedGoal();
        var branch = GoalWorktrees.BranchName(goal.Id);
        var (seed, main, tip) = PrepareDivergence(repo, branch, equivalent: true);
        var isGraft = input == "grafts";
        using var index = GoalGitFactIndex.Build(repo.Root, "main", gitRunner: (directory, arguments) =>
            // A malformed list can prevent git cherry from running. Supply its known
            // pre-override result to reach the real tree-content fallback in those rows.
            !isGraft && arguments[0] == "cherry"
                ? new(0, $"+ {tip}\n", "")
                : GoalGitFactIndex.RunGitCli(directory, arguments));
        if (isGraft)
        {
            var info = Path.Combine(repo.Root, ".git", "info");
            Directory.CreateDirectory(info);
            File.WriteAllText(Path.Combine(info, "grafts"), $"{tip} {seed}\n");
        }
        else
        {
            File.WriteAllText(ShallowPath(repo), input.Replace("{id}", seed, StringComparison.Ordinal)
                .Replace("{short}", seed[..7], StringComparison.Ordinal));
        }

        var reference = GoalBranchTreeContentDetector.Classify(repo.Root, main, branch, tip, GoalGitFactIndex.RunGitCli);
        if (isGraft) Assert.Equal(GoalBranchContentState.EquivalentToMain, reference);
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var facts = index.BuildGoalBranchFacts(goal);
        var totals = window.Close();

        Assert.Equal(reference == GoalBranchContentState.EquivalentToMain ? reference : GoalBranchContentState.AbsentFromMain,
            facts.ContentState);
        Assert.Equal(1, index.TreeContentFallbackCount);
        Assert.Equal(1, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["merge-base"].Launches);
        Assert.DoesNotContain("cat-file", totals.Subcommands.Keys);
    }

    private static void AssertReaderMatchesGit(Repository repo, string main, string branch, string tip,
        string? expectedBase, GoalBranchContentState expectedState)
    {
        var reference = GoalBranchTreeContentDetector.Classify(repo.Root, main, branch, tip, GoalGitFactIndex.RunGitCli);
        Assert.Equal(expectedState, reference);
        using var reader = new GoalBranchObjectReader(repo.Root);
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("classification");
        var actual = GoalBranchTreeContentDetector.Classify(
            repo.Root, main, branch, tip, GoalGitFactIndex.RunGitCli, reader, out var usedFallback);
        var totals = window.Close();

        Assert.False(usedFallback);
        Assert.Equal(reference, actual);
        Assert.DoesNotContain("merge-base", totals.Subcommands.Keys);
        Assert.DoesNotContain("diff-tree", totals.Subcommands.Keys);
        Assert.Equal(expectedBase, reader.FindUniqueMergeBase(main, tip));
    }

    private static (string Seed, string Main, string Tip) PrepareDivergence(Repository repo, string branch, bool equivalent)
    {
        var seed = Resolve(repo, "HEAD");
        repo.Run("branch", "main", seed);
        repo.Run("switch", "-c", branch, seed);
        if (equivalent) CommitSeedEdit(repo, "final");
        else repo.Commit("branch-work");
        var tip = Resolve(repo, "HEAD");
        repo.Run("switch", "main");
        if (equivalent)
        {
            CommitSeedEdit(repo, "intermediate");
            CommitSeedEdit(repo, "final");
        }
        else repo.Commit("main-work");
        return (seed, Resolve(repo, "HEAD"), tip);
    }

    private static void CommitSeedEdit(Repository repo, string contents)
    {
        File.WriteAllText(Path.Combine(repo.Root, "seed.txt"), contents);
        repo.Run("add", "seed.txt");
        repo.Run("-c", "user.name=Tests", "-c", "user.email=tests@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "-m", contents);
    }

    private static string WriteCommit(Repository repo, string tree, int offsetSeconds, string message, params string[] parents)
    {
        var identity = FormattableString.Invariant($"Tests <tests@example.invalid> {978307200 + offsetSeconds} +0000");
        var parentHeaders = string.Concat(parents.Select(parent => $"parent {parent}\n"));
        var content = $"tree {tree}\n{parentHeaders}author {identity}\ncommitter {identity}\n\n{message}\n";
        var result = GitCli.RunWithStandardInput(repo.Root, GitCli.DefaultTimeoutMilliseconds, content,
            "hash-object", "-t", "commit", "-w", "--stdin");
        Assert.True(result.Succeeded, result.Error);
        return result.Output.Trim();
    }

    private static string[] GitMergeBases(Repository repo, string main, string tip)
    {
        var result = GitCli.Run(repo.Root, "merge-base", "--all", main, tip);
        Assert.True(result.ExitCode is 0 or 1, result.Error);
        return result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static void AssertHasParent(Repository repo, string commit, string parent) =>
        Assert.Contains($"parent {parent}", repo.Run("cat-file", "-p", commit).Split('\n', StringSplitOptions.TrimEntries));

    private static string Resolve(Repository repo, string revision) => repo.Run("rev-parse", revision).Trim();

    private static string ShallowPath(Repository repo) => Path.Combine(repo.Root, ".git", "shallow");

    private static Goal VerifiedGoal()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Shallow reader fixture", [new TaskSpec(TaskId.New(), "Work", AgentRole.Developer)]);
        return Goal.FromSnapshot(goal.ToSnapshot() with { Status = GoalStatus.Verified });
    }
}
