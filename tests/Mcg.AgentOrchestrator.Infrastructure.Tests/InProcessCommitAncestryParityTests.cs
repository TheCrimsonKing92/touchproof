using Mcg.AgentOrchestrator.Infrastructure;
using Fixture = GitRefFileResolverParityTests.Fixture;
using Decline = Mcg.AgentOrchestrator.Infrastructure.InProcessCommitAncestry.Decline;

[Collection(CommitPairReadMemoGitConfigCollection.Name)]
public sealed class InProcessCommitAncestryParityTests
{
    private static string Common(Fixture repo) => Path.Combine(repo.Repo, ".git");

    private static string Commit(Fixture repo, string message)
    {
        repo.Git("commit", "--allow-empty", "-m", message);
        return repo.Oracle("HEAD");
    }

    private static GitCli.GitResult Unexpected(string directory, string[] args) =>
        throw new InvalidOperationException($"Unexpected git in {directory}: {string.Join(" ", args)}");

    private static GitCli.GitResult RunMergeGit(string directory, params string[] args)
    {
        using var scope = InProcessGitFunnel.Observe(realOnly: true);
        return InfrastructureTestSupport.RunFixtureGit(directory, args);
    }

    private static GitCli.GitResult RunAncestryGit(string directory, params string[] args)
    {
        using var scope = InProcessGitFunnel.Observe(realOnly: true);
        Func<string, string[], GitCli.GitResult> run = GitCli.RunForRepository;
        return InfrastructureTestSupport.RunFixtureGit(directory, args, () => run(directory, args));
    }

    private static void CheckAncestry(Fixture repo, string first, string second)
    {
        var expected = RunAncestryGit(repo.Repo, "merge-base", "--is-ancestor", first, second);
        Assert.InRange(expected.ExitCode, 0, 1);
        Assert.Null(InProcessCommitAncestry.IsAncestor(Common(repo), first, second, out var actual));
        Assert.Equal(expected.ExitCode == 0, actual);
        Assert.Equal(expected, new GitAncestryMemo(4, Unexpected).IsAncestor(Common(repo), first, second, repo.Repo));
        var pair = new CommitPairReadMemo(4).IsAncestor(repo.Repo, first, second, Unexpected);
        Assert.Null(pair.UncacheableCommand);
        Assert.Equal(actual, pair.Value);
    }

    private static void CheckPair(Fixture repo, string first, string second)
    {
        CheckAncestry(repo, first, second);
        var expected = RunMergeGit(repo.Repo, "merge-base", first, second);
        Assert.InRange(expected.ExitCode, 0, 1);
        Assert.Null(InProcessCommitAncestry.MergeBase(Common(repo), first, second, out var actual));
        Assert.Equal(expected.Succeeded ? expected.Output.Trim() : null, actual);
        var memo = new CommitPairReadMemo(4);
        var result = memo.MergeBase(repo.Repo, first, second, Unexpected);
        Assert.Equal(expected.Output.Trim(), result.Value);
        Assert.Equal(expected.Succeeded ? null : (int?)expected.ExitCode, result.UncacheableCommand?.ExitCode);
        Assert.Equal(actual, memo.ResolveMergeBaseScalar(repo.Repo, first, second));
    }

    [Fact]
    public void FastForwardPair_MatchesGit()
    {
        using var repo = new Fixture();
        var first = repo.Oracle("HEAD");
        Commit(repo, "middle");
        var last = Commit(repo, "last");
        CheckPair(repo, first, last);
        CheckPair(repo, last, first);
        CheckPair(repo, last, last);
    }

    [Fact]
    public void PackedOnlyHistory_MatchesGit()
    {
        using var repo = new Fixture();
        var first = repo.Oracle("HEAD");
        var middle = Commit(repo, "middle");
        var last = Commit(repo, "last");
        repo.Git("repack", "-a", "-d");
        repo.Git("prune-packed");
        foreach (var id in new[] { first, middle, last })
            Assert.False(File.Exists(Path.Combine(Common(repo), "objects", id[..2], id[2..])));
        CheckPair(repo, first, last);
        CheckPair(repo, last, first);
    }

    [Fact]
    public void UnrelatedHistories_NoMergeBase_MatchesGitExitStatus()
    {
        using var repo = new Fixture();
        var first = repo.Oracle("HEAD");
        repo.Git("checkout", "--orphan", "separate");
        var last = Commit(repo, "unrelated");
        Assert.Equal(1, RunMergeGit(repo.Repo, "merge-base", first, last).ExitCode);
        CheckPair(repo, first, last);
    }

    [Fact]
    public void CrissCrossMergeBase_DeclinesAmbiguous_MemoUsesGitAnswer()
    {
        using var repo = new Fixture();
        var root = repo.Oracle("HEAD");
        var a = Commit(repo, "left");
        repo.Git("checkout", "-b", "other", root);
        var b = Commit(repo, "right");
        repo.Git("merge", "--no-ff", "-s", "ours", "-m", "right merge", a);
        var right = Commit(repo, "right tip");
        repo.Git("checkout", "fixture-main");
        repo.Git("merge", "--no-ff", "-s", "ours", "-m", "left merge", b);
        var left = Commit(repo, "left tip");
        var all = RunMergeGit(repo.Repo, "merge-base", "--all", left, right);
        Assert.True(all.Succeeded, all.Error);
        Assert.Equal(2, all.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        CheckAncestry(repo, a, right);
        CheckAncestry(repo, left, right);
        Assert.Equal(Decline.AmbiguousMergeBase,
            InProcessCommitAncestry.MergeBase(Common(repo), left, right, out _));
        CheckMergeFallback(repo, left, right);
    }

    [Theory]
    [InlineData("shallow")]
    [InlineData("grafts")]
    [InlineData("replace")]
    [InlineData("reftable")]
    [InlineData("environment")]
    public void HistoryOverride_DeclinesWithReason_MemoUsesGitRunner(string shape)
    {
        using var repo = new Fixture();
        var first = repo.Oracle("HEAD");
        var last = Commit(repo, "last");
        const string variable = "GIT_REPLACE_REF_BASE";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            var reason = Decline.ShallowOrGrafted;
            switch (shape)
            {
                case "shallow":
                    File.WriteAllText(Path.Combine(Common(repo), "shallow"), last + "\n");
                    break;
                case "grafts":
                    Directory.CreateDirectory(Path.Combine(Common(repo), "info"));
                    File.WriteAllText(Path.Combine(Common(repo), "info", "grafts"), last + "\n");
                    break;
                case "replace":
                    repo.Git("replace", "--graft", last);
                    reason = Decline.ReplaceRefs;
                    break;
                case "reftable":
                    repo.Git("replace", "--graft", last);
                    repo.Git("refs", "migrate", "--ref-format=reftable");
                    Assert.Equal(1, RunAncestryGit(repo.Repo, "merge-base", "--is-ancestor", first, last).ExitCode);
                    reason = Decline.UnsupportedObjectFormat;
                    break;
                case "environment":
                    Environment.SetEnvironmentVariable(variable, "refs/alternate/");
                    reason = Decline.EnvironmentOverride;
                    break;
            }
            Assert.Equal(reason, InProcessCommitAncestry.IsAncestor(Common(repo), first, last, out _));
            Assert.Equal(reason, InProcessCommitAncestry.MergeBase(Common(repo), first, last, out _));
            CheckAncestryFallback(repo, first, last);
            CheckMergeFallback(repo, first, last);
        }
        finally
        {
            if (shape == "environment") Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Fact]
    public void VisitBudgetExceeded_DeclinesBudget_MemoUsesGitAnswer()
    {
        using var repo = new Fixture();
        var first = repo.Oracle("HEAD");
        Commit(repo, "middle");
        var last = Commit(repo, "last");
        Assert.Equal(Decline.BudgetExceeded, InProcessCommitAncestry.IsAncestor(Common(repo), first, last, out _, 2));
        Assert.Equal(Decline.BudgetExceeded, InProcessCommitAncestry.MergeBase(Common(repo), first, last, out _, 2));
        Assert.Null(InProcessCommitAncestry.MergeBase(Common(repo), first, last, out var id, 3));
        Assert.Equal(first, id);
        CheckAncestryFallback(repo, first, last, 2);
        CheckMergeFallback(repo, first, last, 2);
    }

    [Fact]
    public void LooseTree_DeclinesUnsupportedFormat()
    {
        using var repo = new Fixture();
        var tree = repo.Oracle("HEAD^{tree}");
        Assert.Equal(Decline.UnsupportedObjectFormat,
            InProcessCommitAncestry.IsAncestor(Common(repo), tree, tree, out _));
    }

    [Fact]
    public void MissingObject_DeclinesObjectNotFound_MemoUsesGitAnswer()
    {
        using var repo = new Fixture();
        var first = repo.Oracle("HEAD");
        var missing = new string('a', 40);
        Assert.Equal(Decline.ObjectNotFound, InProcessCommitAncestry.IsAncestor(Common(repo), missing, missing, out _));
        Assert.Equal(Decline.ObjectNotFound, InProcessCommitAncestry.MergeBase(Common(repo), first, missing, out _));
        CheckAncestryFallback(repo, first, missing);
        CheckMergeFallback(repo, first, missing);
    }

    private static void CheckMergeFallback(Fixture repo, string first, string last,
        int budget = InProcessCommitAncestry.VisitLimit)
    {
        var expected = RunMergeGit(repo.Repo, "merge-base", first, last);
        var calls = 0;
        var result = new CommitPairReadMemo(4, budget).MergeBase(repo.Repo, first, last, (directory, args) =>
        {
            calls++;
            return RunMergeGit(directory, args);
        });
        Assert.Equal(1, calls);
        Assert.Equal(expected.Output.Trim(), result.Value);
        if (!expected.Succeeded) Assert.Equal(expected, Assert.IsType<GitCli.GitResult>(result.UncacheableCommand));
    }

    private static void CheckAncestryFallback(Fixture repo, string first, string last,
        int budget = InProcessCommitAncestry.VisitLimit)
    {
        var expected = RunAncestryGit(repo.Repo, "merge-base", "--is-ancestor", first, last);
        var calls = 0;
        var memo = new GitAncestryMemo(4, (directory, args) =>
        {
            calls++;
            return RunAncestryGit(directory, args);
        }, budget);
        Assert.Equal(expected, memo.IsAncestor(Common(repo), first, last, repo.Repo));
        Assert.Equal(1, calls);
        if (expected.ExitCode > 1)
        {
            Assert.Equal(expected, memo.IsAncestor(Common(repo), first, last, repo.Repo));
            Assert.Equal(2, calls);
        }
    }

    [Fact]
    public void Sha256Commits_DeclineUnsupportedFormat()
    {
        using var repo = new Fixture(sha256: true);
        var first = repo.Oracle("HEAD");
        var last = Commit(repo, "last");
        Assert.Equal(Decline.UnsupportedObjectFormat,
            InProcessCommitAncestry.MergeBase(Common(repo), first, last, out _));
        CheckMergeFallback(repo, first, last);
    }

    [Fact]
    public void EligibleFullIds_MemosAnswerWithoutGitRunner()
    {
        using var repo = new Fixture();
        var first = repo.Oracle("HEAD");
        var middle = Commit(repo, "middle");
        var last = Commit(repo, "last");
        var expected = RunAncestryGit(repo.Repo, "merge-base", "--is-ancestor", first, last);
        Assert.Equal(0, expected.ExitCode);
        var memo = new GitAncestryMemo(4, Unexpected);
        Assert.Equal(expected, memo.IsAncestor(Common(repo), first, last, repo.Repo));
        Assert.Equal(expected, memo.IsAncestor(Common(repo), first, last, repo.Repo));
        Assert.Equal(1, memo.Hits);
        Assert.Equal(1, memo.Misses);
        var previous = GitCli.StartedInfoObserver;
        var launches = 0;
        try
        {
            GitCli.StartedInfoObserver = info =>
            {
                previous?.Invoke(info);
                if (info.WorkingDirectory == repo.Repo) launches++;
            };
            var pairs = new CommitPairReadMemo(4);
            Assert.Equal(middle, new CommitPairReadMemo(4, visitLimit: 1).MergeBase(repo.Repo, middle, last).Value);
            Assert.Equal(first, pairs.ResolveMergeBaseScalar(repo.Repo, first, last));
            Assert.Equal(first, pairs.MergeBase(repo.Repo, first, last, Unexpected).Value);
            Assert.True(pairs.IsAncestor(repo.Repo, first, last, Unexpected).Value);
            Assert.Equal(0, launches);
        }
        finally
        {
            GitCli.StartedInfoObserver = previous;
        }
    }
}
