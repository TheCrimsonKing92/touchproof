using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

[Collection("IsolatedProcessSpawning")]
public sealed class CandidateMergeBaseResolverParityTests
{
    [Theory]
    [InlineData("linear")]
    [InlineData("diverged")]
    [InlineData("merges")]
    [InlineData("packed")]
    public void InProcess_MatchesGit(string history)
    {
        using var repo = new Repository();
        var seed = repo.Run("rev-parse", "HEAD").Trim();
        var tree = repo.Run("rev-parse", "HEAD^{tree}").Trim();
        var main = history == "linear" ? seed : WriteCommit(repo, tree, 1, "main", seed);
        var head = WriteCommit(repo, tree, 2, "candidate", seed);
        var expectedBase = seed;
        if (history == "merges")
        {
            head = WriteCommit(repo, tree, 3, "merge main into candidate", head, main);
            expectedBase = main;
            main = WriteCommit(repo, tree, 4, "advance main", main);
        }

        repo.Run("branch", "main", main);
        var worktree = AddWorktree(repo, head);
        if (history == "packed")
        {
            repo.Run("pack-refs", "--all");
            repo.Run("repack", "-a", "-d");
            repo.Run("prune-packed");
            Assert.False(File.Exists(Path.Combine(repo.Root, ".git", "refs", "heads", "main")));
            Assert.False(File.Exists(Path.Combine(repo.Root, ".git", "refs", "heads", "goal", "candidate")));
            foreach (var commit in new[] { seed, main, head })
                Assert.False(File.Exists(Path.Combine(repo.Root, ".git", "objects", commit[..2], commit[2..])));
            Assert.True(GitRefFileResolver.TryResolve(worktree, "refs/heads/main", out var packedMain));
            Assert.Equal(main, packedMain);
            Assert.True(GitRefFileResolver.TryResolve(worktree, "HEAD", out var packedHead));
            Assert.Equal(head, packedHead);
        }

        Assert.Equal((true, expectedBase), ResolveAndAssertParity(worktree, expectedFallbacks: 0));
    }

    [Fact]
    public void CrissCross_FallsBackAndMatchesGit()
    {
        using var repo = new Repository();
        var seed = repo.Run("rev-parse", "HEAD").Trim();
        var tree = repo.Run("rev-parse", "HEAD^{tree}").Trim();
        var left = WriteCommit(repo, tree, 1, "left", seed);
        var right = WriteCommit(repo, tree, 2, "right", seed);
        var main = WriteCommit(repo, tree, 3, "merge right into left", left, right);
        var head = WriteCommit(repo, tree, 4, "merge left into right", right, left);
        repo.Run("branch", "main", main);
        var worktree = AddWorktree(repo, head);

        var bases = GitMergeBases(repo);
        Assert.Equal(new[] { left, right }.Order(StringComparer.Ordinal), bases.Order(StringComparer.Ordinal));
        using var reader = new GoalBranchObjectReader(worktree,
            new MergeTrainGitObjectReader(Path.Combine(repo.Root, ".git")).Read);
        Assert.Null(reader.FindUniqueMergeBase(main, head));

        var (resolved, mergeBase) = ResolveAndAssertParity(worktree, expectedFallbacks: 1);
        Assert.True(resolved);
        Assert.Contains(mergeBase, bases);
    }

    [Theory]
    [InlineData("boundary-hides-base")]
    [InlineData("malformed")]
    public void Shallow_FallsBackAndMatchesGit(string shallow)
    {
        using var repo = new Repository();
        var tree = repo.Run("rev-parse", "HEAD^{tree}").Trim();
        // Skewed dates put the ancestor in the candidate set before reduction.
        var ancestor = WriteCommit(repo, tree, 3, "ancestor");
        var boundary = WriteCommit(repo, tree, 1, "boundary", ancestor);
        var descendant = WriteCommit(repo, tree, 2, "descendant", boundary);
        var main = WriteCommit(repo, tree, 4, "main", descendant, ancestor);
        var head = WriteCommit(repo, tree, 5, "candidate", ancestor, descendant);
        repo.Run("branch", "main", main);
        var worktree = AddWorktree(repo, head);
        Assert.Equal(descendant, Assert.Single(GitMergeBases(repo)));

        var malformed = shallow == "malformed";
        File.WriteAllText(Path.Combine(repo.Root, ".git", "shallow"), malformed ? "malformed\n" : $"{boundary}\n");
        using var reader = new GoalBranchObjectReader(worktree,
            new MergeTrainGitObjectReader(Path.Combine(repo.Root, ".git")).Read);
        if (malformed)
        {
            Assert.Throws<NotSupportedException>(() => reader.FindUniqueMergeBase(main, head));
            Assert.False(ResolveAndAssertParity(worktree, expectedFallbacks: 1).Resolved);
        }
        else
        {
            var bases = GitMergeBases(repo);
            Assert.Equal(new[] { ancestor, descendant }.Order(StringComparer.Ordinal), bases.Order(StringComparer.Ordinal));
            Assert.Null(reader.FindUniqueMergeBase(main, head));
            var (resolved, mergeBase) = ResolveAndAssertParity(worktree, expectedFallbacks: 1);
            Assert.True(resolved);
            Assert.Contains(mergeBase, bases);
        }
    }

    [Fact]
    public void UnresolvableIntegrationRef_FallsBackAndMatchesGit()
    {
        using var repo = new Repository();
        var worktree = AddWorktree(repo, "HEAD");
        Assert.False(GitRefFileResolver.TryResolve(worktree, "refs/heads/main", out _));
        Assert.False(ResolveAndAssertParity(worktree, expectedFallbacks: 1).Resolved);
    }

    internal static string AddWorktree(Repository repo, string head)
    {
        var path = Path.Combine(repo.Root, "worktree");
        repo.Run("worktree", "add", "-b", "goal/candidate", path, head);
        Assert.True(File.Exists(Path.Combine(path, ".git")));
        return path;
    }

    internal static string WriteCommit(Repository repo, string tree, int offsetSeconds, string message, params string[] parents)
    {
        var identity = FormattableString.Invariant($"Tests <tests@example.invalid> {978307200 + offsetSeconds} +0000");
        var parentHeaders = string.Concat(parents.Select(parent => $"parent {parent}\n"));
        var content = $"tree {tree}\n{parentHeaders}author {identity}\ncommitter {identity}\n\n{message}\n";
        var result = GitCli.RunWithStandardInput(repo.Root, GitCli.DefaultTimeoutMilliseconds, content,
            "hash-object", "-t", "commit", "-w", "--stdin");
        Assert.True(result.Succeeded, result.Error);
        return result.Output.Trim();
    }

    private static string[] GitMergeBases(Repository repo) =>
        repo.Run("merge-base", "--all", "refs/heads/main", "refs/heads/goal/candidate")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static (bool Resolved, string MergeBase) ReadGitMergeBase(string worktree, string integrationBranch)
    {
        // Query Git directly so the parity baseline leaves the resolver's memo cold.
        var result = GitCli.Run(worktree, GitCli.DefaultTimeoutMilliseconds, "merge-base",
            $"refs/heads/{integrationBranch}", "HEAD");
        var mergeBase = result.Output.Trim();
        return (result.Succeeded && result.ProcessStarted && !result.DrainTimedOut && mergeBase.Length != 0, mergeBase);
    }

    private static (bool Resolved, string MergeBase) ResolveAndAssertParity(string worktree, int expectedFallbacks)
    {
        var (expected, expectedBase) = ReadGitMergeBase(worktree, "main");
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");
        var resolved = CandidateMergeBaseResolver.TryResolve(worktree, "main", out var mergeBase);
        var totals = window.Close();

        Assert.Equal(expected, resolved);
        Assert.Equal(expectedBase, mergeBase);
        Assert.Equal(expectedFallbacks, totals.TreeContentFallbacks);
        Assert.Equal(expectedFallbacks, totals.Total.Launches);
        if (expectedFallbacks > 0)
            Assert.Equal(1, totals.Subcommands["merge-base"].Launches);
        return (resolved, mergeBase);
    }
}
