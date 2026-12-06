using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection(CommitPairReadMemoGitConfigCollection.Name)]
public sealed class CommitPairReadMemoTests
{
    [Fact]
    public void ChangeRiskAndWorktrees_SamePair_ShareOneDiffAndEqualFiles()
    {
        using var config = CommitFactMemoRepository.UseDefaultGitConfig();
        using var repo = new Repository();
        var goal = GoalId.New();
        var branch = GoalWorktrees.BranchName(goal);
        repo.Git("checkout", "-b", branch);
        var tip = repo.Commit("src/Feature.cs");
        repo.Git("checkout", "main");
        repo.Launches.Clear();

        Assert.Equal(ChangeRiskTier.Behavior, new ChangeRiskClassificationMemo().Classify(repo.Root, "main", branch));
        var changed = GoalWorktrees.ResolveChangedFilesAgainstHead(repo.Root, goal);
        var riskFiles = ChangeRiskClassificationMemo.ReadChangedFiles(repo.Root, "main", branch);

        Assert.True(changed.Succeeded, changed.FailureReason);
        Assert.Equal(new[] { "src/Feature.cs" }, changed.Files);
        Assert.Equal(changed.Files, riskFiles.AsEnumerable());
        Assert.Equal(new[] { "diff", "--name-only", $"{repo.Base}...{tip}" }, Assert.Single(repo.Launches));
    }

    [Fact]
    public void MergeBaseAndAncestry_MovedRef_RelaunchEachWithNewAnswer()
    {
        using var repo = new Repository();
        var middle = repo.Commit("middle.txt");
        repo.Git("checkout", "-b", "feature");
        var tip = repo.Commit("tip.txt");
        repo.Git("checkout", "--detach", repo.Base);
        var side = repo.Commit("side.txt");
        var memo = new CommitPairReadMemo(8);
        repo.Launches.Clear();

        void ReadTwice(string expectedBase, bool expectedAncestor)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Assert.Equal(expectedBase, memo.MergeBase(repo.Root, "main", "feature").Value);
                var ancestry = memo.IsAncestor(repo.Root, "main", "feature");
                Assert.Null(ancestry.UncacheableCommand);
                Assert.Equal(expectedAncestor, ancestry.Value);
            }
        }

        ReadTwice(middle, true);
        Assert.Collection(repo.Launches,
            args => Assert.Equal(new[] { "merge-base", middle, tip }, args),
            args => Assert.Equal(new[] { "merge-base", "--is-ancestor", middle, tip }, args));
        repo.Git("update-ref", "refs/heads/main", side);
        repo.Launches.Clear();

        ReadTwice(repo.Base, false);
        Assert.Collection(repo.Launches,
            args => Assert.Equal(new[] { "merge-base", side, tip }, args),
            args => Assert.Equal(new[] { "merge-base", "--is-ancestor", side, tip }, args));
    }

    [Fact]
    public void MergeBase_MissingObject_RelaunchesAfterObjectArrives()
    {
        using var local = new Repository();
        using var remote = new Repository();
        remote.Git("fetch", local.Root, "main");
        remote.Git("reset", "--hard", "FETCH_HEAD");
        var tip = remote.Commit("remote.txt");
        var memo = new CommitPairReadMemo(8);
        Assert.Equal(local.Base, memo.MergeBase(remote.Root, local.Base, tip).Value);
        Assert.Equal("merge-base", remote.Launches[^1][0]);
        local.Launches.Clear();

        var failed = memo.MergeBase(local.Root, local.Base, tip);
        Assert.NotEqual(0, Assert.IsType<GitCli.GitResult>(failed.UncacheableCommand).ExitCode);
        Assert.Equal("merge-base", Assert.Single(local.Launches)[0]);
        local.Git("fetch", remote.Root, "main");
        local.Launches.Clear();

        Assert.Equal(local.Base, memo.MergeBase(local.Root, local.Base, tip).Value);
        Assert.Equal(local.Base, memo.MergeBase(local.Root, local.Base, tip).Value);
        Assert.Equal("merge-base", Assert.Single(local.Launches)[0]);
    }

    [Theory]
    [InlineData(1, "", true)]
    [InlineData(128, "injected git failure", false)]
    [InlineData(1, "git stdout read failed: injected pipe failure", false)]
    public void Ancestry_FailedOrIncompleteRead_RelaunchesAndCachesTrue(int exitCode, string error, bool drainTimedOut)
    {
        using var repo = new Repository();
        var tip = repo.Commit("downstream.txt");
        var memo = new CommitPairReadMemo(8);
        repo.Launches.Clear();

        var failure = new GitCli.GitResult(exitCode, "", error, DrainTimedOut: drainTimedOut);
        var failed = memo.IsAncestor(repo.Root, repo.Base, tip, (_, _) => failure);
        Assert.Equal(failure, Assert.IsType<GitCli.GitResult>(failed.UncacheableCommand));
        Assert.Empty(repo.Launches);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var answer = memo.IsAncestor(repo.Root, repo.Base, tip);
            Assert.Null(answer.UncacheableCommand);
            Assert.True(answer.Value);
        }
        Assert.Equal(new[] { "merge-base", "--is-ancestor", repo.Base, tip }, Assert.Single(repo.Launches));
    }

    [Fact]
    public void MergeBase_LinkedWorktreeAndRoot_ShareOneLaunch()
    {
        using var repo = new Repository();
        var tip = repo.Commit("tip.txt");
        var worktree = Path.Combine(repo.Root, "linked");
        repo.Git("worktree", "add", "--detach", worktree, tip);
        var memo = new CommitPairReadMemo(8);
        repo.Launches.Clear();

        Assert.Equal(repo.Base, memo.MergeBase(repo.Root, repo.Base, tip).Value);
        Assert.Equal(repo.Base, memo.MergeBase(worktree, repo.Base, tip).Value);
        Assert.Equal("merge-base", Assert.Single(repo.Launches)[0]);
    }

    [Fact]
    public void CandidateAndScalarMergeBase_OrderedPair_SharesLaunch()
    {
        using var repo = new Repository();
        repo.Git("checkout", "-b", "feature");
        var tip = repo.Commit("tip.txt");
        repo.Launches.Clear();

        Assert.True(GoalWorktrees.TryResolveCandidateMergeBase(repo.Root, "main", out var candidateBase));
        Assert.Equal(repo.Base, candidateBase);
        Assert.Equal(candidateBase, GoalAcceptanceVerifier.ResolveGitScalar(repo.Root, "merge-base", "main", "HEAD"));
        Assert.Equal(new[] { "merge-base", repo.Base, tip }, Assert.Single(repo.Launches));
    }

    [Fact]
    public void ChangedFiles_OrderFileOverride_UsesCurrentConfiguredOrder()
    {
        using var config = CommitFactMemoRepository.UseDefaultGitConfig();
        using var repo = new Repository();
        repo.Commit("z.txt");
        var tip = repo.Commit("a.txt");
        var memo = new CommitPairReadMemo(8);
        repo.Launches.Clear();
        for (var attempt = 0; attempt < 2; attempt++)
            Assert.Equal(new[] { "a.txt", "z.txt" }, memo.ChangedFiles(repo.Root, repo.Base, tip).Value.AsEnumerable());
        Assert.Equal("diff", Assert.Single(repo.Launches)[0]);

        var orderFile = Path.Combine(repo.Root, "order.txt");
        File.WriteAllText(orderFile, "z.txt\na.txt\n");
        repo.Git("config", "diff.orderFile", orderFile);
        repo.Launches.Clear();

        Assert.Equal(new[] { "z.txt", "a.txt" }, memo.ChangedFiles(repo.Root, repo.Base, tip).Value.AsEnumerable());
        Assert.Equal("diff", Assert.Single(repo.Launches)[0]);
    }

    [Theory]
    [InlineData("shallow")]
    [InlineData("info/grafts")]
    [InlineData("refs/replace")]
    [InlineData("packed-refs")]
    public void Ancestry_MutableHistoryMarker_BypassesExistingAnswer(string marker)
    {
        using var repo = new Repository();
        var tip = repo.Commit("tip.txt");
        var memo = new CommitPairReadMemo(8);
        repo.Launches.Clear();
        Assert.False(memo.IsAncestor(repo.Root, "main", repo.Base).Value);
        Assert.Equal("merge-base", Assert.Single(repo.Launches)[0]);

        var path = Path.Combine(repo.Root, ".git", marker);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (marker == "refs/replace")
            Directory.CreateDirectory(path);
        else
            File.WriteAllText(path, marker == "packed-refs"
                ? $"# pack-refs with: peeled fully-peeled sorted\n{repo.Base} refs/replace/{tip}\n"
                : "");
        var calls = 0;
        GitCli.GitResult ReadRaw(string _, string[] arguments)
        {
            Assert.Equal("main", arguments[2]);
            calls++;
            return new GitCli.GitResult(0, "", "");
        }

        Assert.True(memo.IsAncestor(repo.Root, "main", repo.Base, ReadRaw).Value);
        Assert.True(memo.IsAncestor(repo.Root, "main", repo.Base, ReadRaw).Value);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Read_AtCapacity_EvictsLeastRecentlyUsedAcrossOperations()
    {
        using var repo = new Repository();
        var tip = repo.Commit("tip.txt");
        var memo = new CommitPairReadMemo(2);
        repo.Launches.Clear();

        Assert.Equal(repo.Base, memo.MergeBase(repo.Root, repo.Base, tip).Value);
        Assert.True(memo.IsAncestor(repo.Root, repo.Base, tip).Value);
        Assert.Equal(repo.Base, memo.MergeBase(repo.Root, repo.Base, tip).Value);
        Assert.Equal(0, memo.MergeCommitCount(repo.Root, repo.Base, tip).Value);
        Assert.Equal(repo.Base, memo.MergeBase(repo.Root, repo.Base, tip).Value);
        Assert.True(memo.IsAncestor(repo.Root, repo.Base, tip).Value);

        Assert.Equal(new[] { "merge-base", "merge-base", "rev-list", "merge-base" },
            repo.Launches.Select(args => args[0]));
        Assert.Equal("--is-ancestor", repo.Launches[^1][1]);
    }

    [Fact]
    public void MergeBase_ConcurrentReaders_UseOneRunner()
    {
        using var repo = new Repository();
        var tip = repo.Commit("tip.txt");
        var memo = new CommitPairReadMemo(8);
        var calls = 0;
        GitCli.GitResult Run(string _, string[] __)
        {
            Interlocked.Increment(ref calls);
            return new GitCli.GitResult(0, repo.Base, "");
        }

        Parallel.For(0, 16, _ => Assert.Equal(repo.Base, memo.MergeBase(repo.Root, repo.Base, tip, Run).Value));
        Assert.Equal(1, calls);
    }

    private sealed class Repository : IDisposable
    {
        private readonly Action<ProcessStartInfo>? _previous = GitCli.StartedInfoObserver;
        internal string Root { get; } = InfrastructureTestSupport.CreateTempDirectory();
        internal List<string[]> Launches { get; } = [];
        internal string Base { get; }

        internal Repository()
        {
            GitCli.StartedInfoObserver = info =>
            {
                _previous?.Invoke(info);
                if (string.Equals(info.WorkingDirectory, Root, StringComparison.OrdinalIgnoreCase) ||
                    info.WorkingDirectory.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    Launches.Add(info.ArgumentList.Skip(GitCli.HardeningArguments.Count).ToArray());
            };
            try
            {
                Git("init", "--initial-branch=main");
                Git("config", "user.name", "Memo fixture");
                Git("config", "user.email", "memo@example.test");
                Git("config", "commit.gpgSign", "false");
                Git("commit", "--allow-empty", "-m", "base");
                Base = Git("rev-parse", "HEAD");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string Git(params string[] arguments)
        {
            string[] protectedArguments = ["-c", $"core.hooksPath={Path.Combine(Root, "no-hooks")}", .. arguments];
            var before = Launches.Count;
            var result = GitCli.RunDirect(Root, protectedArguments);
            Assert.True(result.ProcessStarted && result.Succeeded && !result.DrainTimedOut, result.Error);
            Assert.Equal(before + 1, Launches.Count);
            Assert.Equal(protectedArguments, Launches[^1]);
            return result.Output.Trim();
        }

        internal string Commit(string relativePath)
        {
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "fixture content\n");
            Git("add", "--", relativePath);
            Git("commit", "-m", "add " + relativePath);
            return Git("rev-parse", "HEAD");
        }

        public void Dispose()
        {
            GitCli.StartedInfoObserver = _previous;
            TempRootJanitor.DeleteTree(Root);
        }
    }
}
