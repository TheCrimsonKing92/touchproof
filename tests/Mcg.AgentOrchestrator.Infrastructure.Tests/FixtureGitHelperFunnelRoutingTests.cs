using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each sequence owns its repositories and uses scoped Git observations.
public sealed class FixtureGitHelperFunnelRoutingTests
{
    [Fact]
    public void SoloRouteFixture_ServesSetupAndMatchesRealGit()
    {
        if (!OperatingSystem.IsWindows()) return;

        AssertParity(() =>
        {
            using var fixture = new SoloAttributedFailureRouteFixture();
            Assert.Equal("2", fixture.Git("rev-list", "--count", "HEAD"));
            fixture.Git("rev-list", "--max-count=2", "HEAD");
            return Snapshot(fixture.Repo, "main", "candidate");
        }, ["config-set", "config-set", "add-all", "commit-message", "rev-parse",
            "checkout-new", "add-paths", "commit-message", "rev-parse"], "rev-list");
    }

    [Fact]
    public void LandingExecutorHelpers_ServeBranchSetupAndReadsAndMatchRealGit()
    {
        if (!OperatingSystem.IsWindows()) return;

        const string branch = "fixture-goal";
        AssertParity(() =>
        {
            var repo = LandingExecutorTests.CreateGitRepository();
            try
            {
                LandingExecutorTests.AddGoalBranchCommit(repo, branch, "goal.txt", "fixture goal");
                Assert.Equal(RealGit(repo, "rev-parse", branch), LandingExecutorTests.ReadGit(repo, "rev-parse", branch));
                File.WriteAllText(Path.Combine(repo, "README.md"), "updated\n");
                LandingExecutorTests.ReadGit(repo, "add", "README.md");
                LandingExecutorTests.ReadGit(repo, "commit", "-m", "Update main");
                return Snapshot(repo, "main", branch);
            }
            finally
            {
                LandingExecutorTests.TryDeleteDirectory(repo);
            }
        }, ["checkout-new", "commit-message", "rev-parse", "add-paths", "commit-message"], "checkout");
    }

    [Fact]
    public void RenameEvidenceHelper_ServesSetupAroundRealRenameAndMatchesRealGit()
    {
        if (!OperatingSystem.IsWindows()) return;

        AssertParity(() =>
        {
            using var repo = new TestClassRenameEvidenceTests.Repository(oldOnMain: true);
            TestClassRenameEvidenceTests.Rename(repo.Root,
                TestClassRenameEvidenceTests.OldPath, TestClassRenameEvidenceTests.NewPath, "NewNameTests");
            Assert.Equal(RealGit(repo.Root, "rev-parse", "HEAD"),
                TestClassRenameEvidenceTests.Git(repo.Root, "rev-parse", "HEAD"));
            return Snapshot(repo.Root, "main", "goal");
        }, ["config-set", "config-set", "commit-message", "checkout-new", "rev-parse"], "mv");
    }

    [Fact]
    public void AdditiveConflictHelper_ServesLinkedWorktreeHeadAndMatchesRealGit()
    {
        if (!OperatingSystem.IsWindows()) return;

        var goalId = GoalId.New();
        AssertParity(() =>
        {
            using var fixture = CreateFixture();
            Assert.Equal(fixture.OriginalHead, AdditiveConflictGitFixture.Git(fixture.Worktree, "rev-parse", "HEAD").Trim());
            return Snapshot(fixture.Worktree, "main", GoalWorktrees.BranchName(goalId));
        }, ["rev-parse"]);

        AdditiveConflictGitFixture CreateFixture()
        {
            using var realSetup = InProcessGitFunnel.Observe(realOnly: true);
            return new AdditiveConflictGitFixture(goalId: goalId);
        }
    }

    [Theory]
    [InlineData("sha1")]
    [InlineData("sha256")]
    public void TreeDigestHelper_MatchesRealGitAcrossObjectFormats(string objectFormat)
    {
        if (!OperatingSystem.IsWindows()) return;

        string[] RunSequence()
        {
            using var fixture = new WorktreeTreeDigestFixture(objectFormat: objectFormat);
            Assert.Equal(RealGit(fixture.Repo, "rev-parse", "HEAD"), fixture.Git("rev-parse", "HEAD").Trim());
            Assert.Equal("false", RealGit(fixture.Repo, "config", "--local", "--get-all", "core.filemode"));
            var digest = fixture.Compute();
            Assert.Equal(fixture.OriginalDigest(), digest);
            return [digest, .. Snapshot(fixture.Repo, "fixture-main")];
        }

        // SafeRepository declines sha256 at core.repositoryformatversion, before serving any shape.
        AssertParity(RunSequence, objectFormat == "sha1" ? ["rev-parse"] : [],
            "init", "config", "add", "commit");
    }

    private static void AssertParity(Func<string[]> sequence, string[] expectedShapes, params string[] expectedFallbacks)
    {
        string[] Run(bool realOnly, out string[] served, out string[] launched)
        {
            using var observation = InProcessGitFunnel.Observe(realOnly);
            var state = sequence();
            served = observation.Served;
            launched = observation.Launched;
            return state;
        }

        var routed = Run(realOnly: false, out var served, out var launched);
        var real = Run(realOnly: true, out var controlServed, out _);

        Assert.Empty(controlServed);
        if (expectedShapes.Length == 0)
            Assert.Empty(served);

        var next = 0;
        foreach (var expected in expectedShapes)
        {
            var index = Array.IndexOf(served, expected, next);
            Assert.True(index >= 0, $"Expected {expected} after position {next}. Served: {string.Join(", ", served)}");
            next = index + 1;
        }
        foreach (var fallback in expectedFallbacks)
            Assert.Contains(fallback, launched);
        Assert.Equal(real, routed);
    }

    private static string[] Snapshot(string repo, params string[] revisions)
    {
        var state = new List<string>
        {
            RealGit(repo, "symbolic-ref", "--short", "HEAD"),
            RealGit(repo, "for-each-ref", "--format=%(refname)", "refs/heads")
        };
        Assert.Empty(RealGit(repo, "status", "--porcelain"));
        foreach (var revision in revisions)
        {
            state.Add(RealGit(repo, "rev-parse", revision + "^{tree}"));
            state.Add(RealGit(repo, "ls-tree", "-r", revision));
            state.Add(RealGit(repo, "log", "--format=%s", revision));
            state.Add(RealGit(repo, "rev-list", "--count", revision));
        }
        return state.ToArray();
    }

    private static string RealGit(string repo, params string[] arguments)
    {
        var result = GitCli.RunDirect(repo, arguments);
        Assert.True(result.Succeeded && !result.DrainTimedOut, result.Error);
        return result.Output.ReplaceLineEndings("\n").TrimEnd('\n');
    }
}
