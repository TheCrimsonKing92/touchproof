using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each sequence owns its repositories and uses scoped Git observations.
public sealed class FixtureGitHelperFunnelRoutingTests
{
    [Fact]
    public void SoloRouteFixture_ServesSetupAndMatchesRealGit()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var routedRepo = Directory.CreateDirectory(Path.Combine(root, "routed")).FullName;
            var realRepo = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
            const string identityName = "Solo Route Fixture";
            const string identityEmail = "solo@example.invalid";
            // Native Git inherits the acceptance host's identity unless the call supplies one.
            var commitEnvironment = new Dictionary<string, string>(InProcessGitFunnelCensusShapeParityTests.IdentityDates)
            {
                ["GIT_AUTHOR_NAME"] = identityName,
                ["GIT_AUTHOR_EMAIL"] = identityEmail,
                ["GIT_COMMITTER_NAME"] = identityName,
                ["GIT_COMMITTER_EMAIL"] = identityEmail
            };

            using var observation = InProcessGitFunnel.Observe();
            CompareCall("init", "-q", "-b", "main", "--template=");
            CompareCall("config", "user.name", identityName);
            CompareCall("config", "user.email", identityEmail);
            WriteFile("Sample.Tests.csproj", "<Project />");
            CompareCall("add", ".");
            CompareCall("commit", "-m", "Baseline");
            CompareCall("rev-parse", "HEAD");
            CompareCall("checkout", "-b", "candidate");
            WriteFile("README.md", "candidate");
            CompareCall("add", "README.md");
            CompareCall("commit", "-m", "Candidate");
            CompareCall("rev-parse", "HEAD");
            CompareCall("rev-parse", "HEAD^{tree}");
            CompareCall("rev-list", "--count", "HEAD");
            CompareCall("rev-list", "--max-count=2", "HEAD");

            Assert.Equal(["init", "config-set", "config-set", "add-all", "commit-message", "rev-parse",
                "checkout-new", "add-paths", "commit-message", "rev-parse", "rev-parse", "rev-list-count"],
                observation.Served);
            Assert.Equal(["rev-list"], observation.Launched);
            Assert.Equal(Snapshot(realRepo, "main", "candidate"), Snapshot(routedRepo, "main", "candidate"));

            void WriteFile(string path, string content)
            {
                File.WriteAllText(Path.Combine(routedRepo, path), content);
                File.WriteAllText(Path.Combine(realRepo, path), content);
            }

            void CompareCall(params string[] arguments)
            {
                var real = GitCli.RunDirect(realRepo, null, commitEnvironment, arguments);
                var routed = InfrastructureTestSupport.RunFixtureGit(routedRepo, arguments,
                    () => GitCli.RunDirect(routedRepo, null, commitEnvironment, arguments), commitEnvironment);
                Assert.True(real.Succeeded && !real.DrainTimedOut, real.Error);
                Assert.True(routed.Succeeded && !routed.DrainTimedOut, routed.Error);
                Assert.Equal(real.Output.ReplaceLineEndings("\n"), routed.Output.ReplaceLineEndings("\n"));
                Assert.Equal(real.Error.ReplaceLineEndings("\n"), routed.Error.ReplaceLineEndings("\n"));
            }
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void LandingExecutorHelpers_ServeBranchSetupAndReadsAndMatchRealGit()
    {
        if (!OperatingSystem.IsWindows()) return;

        const string branch = "fixture-goal";
        AssertParity(() =>
        {
            var repo = LandingExecutorGitFixture.CreateGitRepository();
            try
            {
                LandingExecutorGitFixture.AddGoalBranchCommit(repo, branch, "goal.txt", "fixture goal");
                Assert.Equal(RealGit(repo, "rev-parse", branch), LandingExecutorGitFixture.ReadGit(repo, "rev-parse", branch));
                File.WriteAllText(Path.Combine(repo, "README.md"), "updated\n");
                LandingExecutorGitFixture.ReadGit(repo, "add", "README.md");
                LandingExecutorGitFixture.ReadGit(repo, "commit", "-m", "Update main");
                return Snapshot(repo, "main", branch);
            }
            finally
            {
                LandingExecutorGitFixture.TryDeleteDirectory(repo);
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
