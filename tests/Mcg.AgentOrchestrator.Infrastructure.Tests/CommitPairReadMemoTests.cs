using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection(CommitPairReadMemoGitConfigCollection.Name)]
public sealed class CommitPairReadMemoTests
{
    [Theory]
    [InlineData("linear")]
    [InlineData("merge")]
    [InlineData("empty")]
    [InlineData("landed")]
    public void ChangedFilesBetweenCommits_EligiblePair_MatchesGitWithoutLaunching(string shape)
    {
        using var config = CommitFactMemoRepository.UseDefaultGitConfig();
        using var repo = new Repository();
        using var attributes = new DiffConfigScope(repo.Root);
        var baseline = repo.Base;
        var candidate = "HEAD";
        switch (shape)
        {
            case "linear":
                repo.Commit("z.txt");
                candidate = repo.Commit("a.txt");
                break;
            case "merge":
                repo.Git("checkout", "-b", "topic");
                repo.Commit("topic.txt");
                repo.Git("checkout", "main");
                repo.Commit("main.txt");
                repo.Git("merge", "--no-ff", "topic", "-m", "merge topic");
                break;
            case "empty":
                repo.Git("commit", "--allow-empty", "-m", "empty");
                break;
            case "landed":
                repo.Git("checkout", "-b", "candidate");
                repo.Commit("landed.txt");
                repo.Git("checkout", "main");
                repo.Git("merge", "--no-ff", "candidate", "-m", "land candidate");
                repo.Git("checkout", "candidate");
                baseline = repo.Git("merge-base", "main", "HEAD");
                break;
        }

        AssertListingMatchesGit(repo, baseline, candidate, null);
    }

    [Theory]
    [InlineData("rename")]
    [InlineData("shallow")]
    [InlineData("gitlink")]
    [InlineData("quoted")]
    public void ChangedFilesBetweenCommits_Decline_CountsAndRunsOriginalDiffOnce(string shape)
    {
        using var config = CommitFactMemoRepository.UseDefaultGitConfig();
        using var source = shape == "shallow" ? new Repository() : null;
        source?.Commit("source.txt");
        using var repo = new Repository(source?.Root);
        using var attributes = new DiffConfigScope(repo.Root);
        var baseline = repo.Base;
        var candidate = "HEAD";
        var reason = InProcessCommitAncestry.Decline.UnsupportedObjectFormat;
        switch (shape)
        {
            case "rename":
                baseline = repo.Commit("before.txt");
                repo.Git("mv", "before.txt", "after.txt");
                repo.Git("commit", "-m", "rename");
                candidate = repo.Git("rev-parse", "HEAD");
                break;
            case "shallow":
                repo.Commit("local.txt");
                reason = InProcessCommitAncestry.Decline.ShallowOrGrafted;
                break;
            case "gitlink":
                repo.Git("update-index", "--add", "--cacheinfo", $"160000,{baseline},module");
                repo.Git("commit", "-m", "gitlink");
                candidate = repo.Git("rev-parse", "HEAD");
                break;
            case "quoted":
                candidate = repo.Commit("caf\u00e9.txt");
                break;
        }

        AssertListingMatchesGit(repo, baseline, candidate, reason);
    }

    private static void AssertListingMatchesGit(Repository repo, string baseline, string candidate,
        InProcessCommitAncestry.Decline? expectedDecline)
    {
        string[] args = ["diff", "--name-only", "--no-ext-diff", baseline, candidate];
        var expected = repo.Git(args).Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var memo = new CommitPairReadMemo(8);
        var before = DeclineCount();
        repo.Launches.Clear();

        var answer = memo.ChangedFilesBetweenCommits(repo.Root, baseline, candidate, GitCli.Run,
            CommitPairChangedPathsReader.ReadForMemo);

        Assert.Null(answer.UncacheableCommand);
        Assert.Equal(expected, answer.Value.ToArray());
        if (expectedDecline is null)
            Assert.Empty(repo.Launches);
        else
        {
            Assert.Equal(args, Assert.Single(repo.Launches));
            Assert.True(DeclineCount() > before);
        }

        long DeclineCount()
        {
            if (expectedDecline is null) return 0;
            var prefix = $"ancestry_decline_{expectedDecline}=";
            var counter = InProcessCommitAncestry.FormatCounters().Split(' ')
                .Single(value => value.StartsWith(prefix, StringComparison.Ordinal));
            return long.Parse(counter[prefix.Length..], System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private sealed class DiffConfigScope : IDisposable
    {
        private readonly string? _xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        private readonly string? _noSystem = Environment.GetEnvironmentVariable("GIT_ATTR_NOSYSTEM");

        internal DiffConfigScope(string root)
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(root, "empty-config"));
            if (!OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("GIT_ATTR_NOSYSTEM", "1");
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _xdg);
            if (!OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("GIT_ATTR_NOSYSTEM", _noSystem);
        }
    }

    [Fact]
    public void CommitPairReads_LinearEdge_MatchGitWithoutLaunching()
    {
        using var repo = new Repository();
        var tip = repo.Commit("linear.txt");

        AssertCommitPairMatchesGit(repo, repo.Base, tip, expectGit: false);
    }

    [Theory]
    [InlineData("two parents")]
    [InlineData("divergent")]
    [InlineData("different parent")]
    [InlineData("no parents")]
    public void CommitPairReads_OtherHistoryShapes_MatchGitThroughRunner(string shape)
    {
        using var repo = new Repository(sha256: true);
        var baseline = repo.Base;
        string tip;
        if (shape == "no parents")
        {
            tip = repo.Base;
        }
        else
        {
            var middle = repo.Commit("middle.txt");
            if (shape == "different parent")
            {
                tip = repo.Commit("tip.txt");
            }
            else
            {
                baseline = middle;
                repo.Git("checkout", "-b", "side", repo.Base);
                tip = repo.Commit("side.txt");
                if (shape == "two parents")
                {
                    repo.Git("checkout", "main");
                    repo.Git("merge", "--no-ff", "--no-edit", "side");
                    tip = repo.Git("rev-parse", "HEAD");
                }
            }
        }

        AssertCommitPairMatchesGit(repo, baseline, tip, expectGit: true);
    }

    [Theory]
    [InlineData("packed")]
    [InlineData("shallow")]
    [InlineData("replace ref")]
    [InlineData("grafts")]
    [InlineData("abbreviated")]
    [InlineData("symbolic")]
    [InlineData("failed read")]
    public void CommitPairReads_UnsupportedLinearEdge_MatchGitThroughRunner(string shape)
    {
        using var source = shape == "shallow" ? new Repository() : null;
        source?.Commit("shallow-boundary.txt");
        using var repo = new Repository(source?.Root, sha256: shape == "packed");
        var baseline = repo.Commit("baseline.txt");
        var tip = repo.Commit("linear.txt");
        var objects = Path.Combine(repo.Root, ".git", "objects");
        var loose = Path.Combine(objects, tip[..2], tip[2..]);
        Assert.True(File.Exists(loose), loose);
        switch (shape)
        {
            case "packed":
                repo.Git("repack", "-a", "-d");
                Assert.False(File.Exists(loose));
                break;
            case "shallow":
                Assert.Equal("true", repo.Git("rev-parse", "--is-shallow-repository"));
                break;
            case "replace ref":
                repo.Git("replace", "--graft", tip, repo.Base);
                Assert.Equal(repo.Base, repo.Git("merge-base", baseline, tip));
                break;
            case "grafts":
                var info = Path.Combine(repo.Root, ".git", "info");
                Directory.CreateDirectory(info);
                File.WriteAllText(Path.Combine(info, "grafts"), $"{tip} {repo.Base}\n");
                Assert.Equal(repo.Base, repo.Git("merge-base", baseline, tip));
                break;
            case "abbreviated":
                tip = repo.Git("rev-parse", "--short=12", tip);
                break;
            case "symbolic":
                tip = "HEAD";
                break;
            case "failed read":
                File.SetAttributes(loose, File.GetAttributes(loose) & ~FileAttributes.ReadOnly);
                File.WriteAllText(loose, "invalid loose object");
                break;
        }

        AssertCommitPairMatchesGit(repo, baseline, tip, expectGit: true, expectFailure: shape == "failed read",
            expectedCommands: shape == "symbolic" ? ["rev-list"] : null);
    }

    private static void AssertCommitPairMatchesGit(Repository repo, string baseline, string tip, bool expectGit,
        bool expectFailure = false, string[]? expectedCommands = null)
    {
        var expectedBase = repo.GitResult("merge-base", baseline, tip);
        var expectedCount = repo.GitResult("rev-list", "--merges", "--count", $"{baseline}..{tip}");
        Assert.Equal(!expectFailure, expectedBase.Succeeded);
        Assert.Equal(!expectFailure, expectedCount.Succeeded);
        repo.Launches.Clear();

        var memo = new CommitPairReadMemo(8);
        var mergeBase = memo.MergeBase(repo.Root, baseline, tip);
        var mergeCount = memo.MergeCommitCount(repo.Root, baseline, tip);

        Assert.Equal(expectedBase.Output.Trim(), mergeBase.Value);
        Assert.Equal(int.TryParse(expectedCount.Output.Trim(), out var count) ? count : 0, mergeCount.Value);
        if (expectFailure)
        {
            Assert.Equal(expectedBase.ExitCode, Assert.IsType<GitCli.GitResult>(mergeBase.UncacheableCommand).ExitCode);
            Assert.Equal(expectedCount.ExitCode, Assert.IsType<GitCli.GitResult>(mergeCount.UncacheableCommand).ExitCode);
        }
        else
        {
            Assert.Null(mergeBase.UncacheableCommand);
            Assert.Null(mergeCount.UncacheableCommand);
        }

        Assert.Equal(expectedCommands ?? (expectGit ? ["merge-base", "rev-list"] : Array.Empty<string>()),
            repo.Launches.Select(args => args[0]));
    }

    [Theory]
    [InlineData("fast-forward")]
    [InlineData("packed-only")]
    [InlineData("criss-cross")]
    [InlineData("unrelated")]
    public void MergeBase_FullRefAndHead_MatchGitWithoutLaunch(string history)
    {
        using var repo = new Repository();
        const string branch = "refs/heads/main";
        repo.Git("checkout", "-b", "feature");
        var first = repo.Commit("first.txt");
        var tip = repo.Commit("tip.txt");
        switch (history)
        {
            case "packed-only":
                repo.Git("repack", "-a", "-d");
                repo.Git("prune-packed");
                foreach (var id in new[] { repo.Base, first, tip })
                    Assert.False(File.Exists(Path.Combine(repo.Root, ".git", "objects", id[..2], id[2..])));
                break;
            case "criss-cross":
                // Cross the two merges, then fork from one parent so the best base is unique.
                var tree = repo.Git("rev-parse", "HEAD^{tree}");
                var other = repo.Git("commit-tree", tree, "-p", repo.Base, "-m", "other");
                var left = repo.Git("commit-tree", tree, "-p", first, "-p", other, "-m", "left");
                var right = repo.Git("commit-tree", tree, "-p", other, "-p", first, "-m", "right");
                repo.Git("update-ref", branch, repo.Git("commit-tree", tree, "-p", left, "-p", right, "-m", "join"));
                Assert.Equal(first, repo.Git("merge-base", "--all", branch, "HEAD"));
                break;
            case "unrelated":
                repo.Git("checkout", "--orphan", "unrelated");
                repo.Git("commit", "--allow-empty", "-m", "other root");
                break;
        }

        var expected = repo.GitResult("merge-base", branch, "HEAD");
        repo.Launches.Clear();
        var memo = new CommitPairReadMemo(8);
        var answer = memo.MergeBase(repo.Root, branch, "HEAD");
        Assert.Equal(expected.Output.Trim(), answer.Value);
        if (history == "unrelated")
        {
            Assert.Equal(1, expected.ExitCode);
            Assert.Empty(expected.Output);
            Assert.Equal(1, Assert.IsType<GitCli.GitResult>(answer.UncacheableCommand).ExitCode);
            Assert.Null(memo.ResolveMergeBaseScalar(repo.Root, branch, "HEAD"));
        }
        else
        {
            Assert.True(expected.Succeeded, expected.Error);
            Assert.Null(answer.UncacheableCommand);
        }
        Assert.Empty(repo.Launches);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("shallow")]
    public void MergeBase_HistoryOverride_UsesGitOnce(string marker)
    {
        using var source = marker == "shallow" ? new Repository() : null;
        source?.Commit("boundary.txt");
        using var repo = new Repository(source?.Root);
        var baseline = repo.Commit("baseline.txt");
        repo.Git("checkout", "-b", "feature");
        var tip = repo.Commit("tip.txt");
        if (marker == "replace")
            repo.Git("replace", "--graft", tip, repo.Base);
        const string branch = "refs/heads/main";
        var expected = repo.Git("merge-base", branch, "HEAD");
        Assert.Equal(marker == "replace" ? repo.Base : baseline, expected);
        repo.Launches.Clear();

        var answer = new CommitPairReadMemo(8).MergeBase(repo.Root, branch, "HEAD");
        Assert.Null(answer.UncacheableCommand);
        Assert.Equal(expected, answer.Value);
        Assert.Equal(new[] { "merge-base", branch, "HEAD" }, Assert.Single(repo.Launches));
    }

    [Theory]
    [InlineData("main", "HEAD")]
    [InlineData("HEAD", "main")]
    public void MergeBase_BareBranchAndHead_MatchesGitWithoutLaunch(string first, string second)
    {
        using var repo = new Repository();
        repo.Git("checkout", "-b", "feature");
        repo.Commit("tip.txt");
        var expected = repo.Git("merge-base", first, second);
        repo.Launches.Clear();

        var answer = new CommitPairReadMemo(8).MergeBase(repo.Root, first, second);
        Assert.Equal(expected, answer.Value);
        Assert.Empty(repo.Launches);
    }

    [Fact]
    public void ResolveGitScalar_BareMainMergeBase_MatchesGitWithoutLaunch()
    {
        using var repo = new Repository();
        repo.Git("checkout", "-b", "feature");
        repo.Commit("tip.txt");
        var expected = repo.Git("merge-base", "main", "HEAD");
        repo.Launches.Clear();

        Assert.Equal(expected, GoalAcceptanceVerifier.ResolveGitScalar(repo.Root, "merge-base", "main", "HEAD"));
        Assert.Empty(repo.Launches);
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("missing")]
    [InlineData("criss-cross")]
    public void MergeBase_BareNameDecline_MatchesGitWithOneLaunch(string shape)
    {
        using var repo = new Repository();
        repo.Git("checkout", "-b", "feature");
        var tip = repo.Commit("tip.txt");
        var branch = shape == "missing" ? "no-such-branch" : "main";
        if (shape == "ambiguous")
            repo.Git("tag", "main", tip);
        var first = branch;
        var second = "HEAD";
        if (shape == "criss-cross")
        {
            var tree = repo.Git("rev-parse", "HEAD^{tree}");
            var other = repo.Git("commit-tree", tree, "-p", repo.Base, "-m", "other");
            first = repo.Git("commit-tree", tree, "-p", tip, "-p", other, "-m", "left");
            second = repo.Git("commit-tree", tree, "-p", other, "-p", tip, "-m", "right");
            repo.Git("update-ref", "refs/heads/main", first);
            repo.Git("update-ref", "HEAD", second);
        }
        var expected = repo.GitResult("merge-base", branch, "HEAD");
        Assert.Equal(shape != "missing", expected.Succeeded);
        repo.Launches.Clear();

        var answer = new CommitPairReadMemo(8).MergeBase(repo.Root, branch, "HEAD");
        Assert.Equal(expected.Output.Trim(), answer.Value);
        if (!expected.Succeeded)
            Assert.Equal(expected.ExitCode, answer.UncacheableCommand?.ExitCode);
        Assert.Equal(new[] { "merge-base", first, second }, Assert.Single(repo.Launches));
    }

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
        Assert.Equal(new[] { "merge-base", "--is-ancestor", middle, tip }, Assert.Single(repo.Launches));
        repo.Git("update-ref", "refs/heads/main", side);
        repo.Launches.Clear();

        ReadTwice(repo.Base, false);
        Assert.Equal(new[] { "merge-base", "--is-ancestor", side, tip }, Assert.Single(repo.Launches));
    }

    [Fact]
    public void MergeBase_MissingObject_RelaunchesAfterObjectArrives()
    {
        using var local = new Repository(sha256: true);
        using var remote = new Repository(sha256: true);
        remote.Git("fetch", local.Root, "main");
        remote.Git("reset", "--hard", "FETCH_HEAD");
        remote.Commit("intermediate.txt");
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
        using var repo = new Repository(sha256: true);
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
        using var repo = new Repository(sha256: true);
        repo.Commit("intermediate.txt");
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
        Assert.Empty(repo.Launches);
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
        using var repo = new Repository(sha256: true);
        repo.Commit("intermediate.txt");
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
        using var repo = new Repository(sha256: true);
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

        internal Repository(string? shallowSource = null, bool sha256 = false)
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
                if (shallowSource is null)
                    Git("init", "--initial-branch=main", "--template=", sha256 ? "--object-format=sha256" : "--object-format=sha1");
                else
                    Git("clone", "--depth=1", new Uri(shallowSource).AbsoluteUri, ".");
                Git("config", "user.name", "Memo fixture");
                Git("config", "user.email", "memo@example.test");
                Git("config", "commit.gpgSign", "false");
                if (shallowSource is null) Git("commit", "--allow-empty", "-m", "base");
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
            var result = GitResult(arguments);
            Assert.True(result.Succeeded, result.Error);
            return result.Output.Trim();
        }

        internal GitCli.GitResult GitResult(params string[] arguments)
        {
            string[] protectedArguments = ["-c", $"core.hooksPath={Path.Combine(Root, "no-hooks")}", .. arguments];
            var before = Launches.Count;
            var result = GitCli.RunDirect(Root, protectedArguments);
            Assert.True(result.ProcessStarted && !result.DrainTimedOut, result.Error);
            Assert.Equal(before + 1, Launches.Count);
            Assert.Equal(protectedArguments, Launches[^1]);
            return result;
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
