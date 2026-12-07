using Mcg.AgentOrchestrator.Infrastructure;

[Collection(TestCollections.CliProcessEnvironment)]
public sealed class FixtureGitHelperFunnelRoutingSecondTests
{
    private static readonly string[] GitIdentityVariables =
        ["GIT_AUTHOR_NAME", "GIT_AUTHOR_EMAIL", "GIT_COMMITTER_NAME", "GIT_COMMITTER_EMAIL"];

    [Fact]
    public void FixtureGit_ServesSetupAndMatchesRealGit()
    {
        AssertParity(() =>
        {
            var root = SharedTestSupport.CreateTempDirectory();
            try
            {
                void Git(params string[] args) => ReviewerBuildEvidencePackageLifecycleTests.Fixture.Git(root, args);
                Git("init", "-b", "main", "--template=");
                Git("config", "user.name", "Fixture routing");
                Git("config", "user.email", "fixture@example.invalid");
                Git("config", "core.autocrlf", "false");
                File.WriteAllText(Path.Combine(root, "seed.txt"), "seed\n");
                Git("add", "seed.txt");
                Git("commit", "-m", "Seed");
                Git("checkout", "-b", "topic");
                File.WriteAllText(Path.Combine(root, "seed.txt"), "staged update\n");
                Git("add", "seed.txt");
                return Snapshot(root, "main", "topic");
            }
            finally
            {
                SharedTestSupport.RemoveTempDirectory(root);
            }
        }, ["init", "config-set", "config-set", "config-set", "add-paths", "commit-message", "checkout-new",
            "add-paths"]);
    }

    [Fact]
    public void SourceRevertedProbeFixtureGit_ServesSetupAndMatchesRealGit()
    {
        AssertParity(() =>
        {
            using var fixture = new SourceRevertedProbeFixture();
            Assert.Equal(RealGit(fixture.Root, "rev-parse", "HEAD"), fixture.CandidateSha);
            return Snapshot(fixture.Root, "main", "goal/source-reverted");
        }, ["init", "config-set", "config-set", "add-ignore-aware", "commit-message", "checkout-new",
            "add-ignore-aware", "rev-parse"], "commit");
    }

    [Fact]
    public void InProcessGitFixture_ServesSetupAndMatchesRealGit()
    {
        AssertParity(() =>
        {
            using var fixture = new InProcessGitFixture();
            Assert.Equal(RealGit(fixture.Repository, "rev-parse", "HEAD"), fixture.Git("rev-parse", "HEAD"));
            return Snapshot(fixture.Repository, "trunk", "topic");
        }, ["init", "config-set", "config-set", "add-paths", "commit-message", "branch-create",
            "add-paths", "commit-message"]);
    }

    [Fact]
    public void PromotionFactBackfillFixtureGit_ServesSetupAndMatchesRealGit()
    {
        AssertParity(() =>
        {
            using var fixture = new PromotionFactBackfillFixture();
            Assert.Equal(RealGit(fixture.Root, "rev-parse", "trunk"), fixture.Promoted);
            return Snapshot(fixture.Root, "trunk", "candidate", "unmerged");
        }, ["init", "config-set", "config-set", "config-set", "config-set", "add-paths", "commit-message",
            "checkout-new", "add-paths", "commit-message", "rev-parse", "checkout-existing", "add-paths",
            "commit-message", "rev-parse", "rev-parse", "checkout-new", "commit-message", "rev-parse",
            "checkout-existing"], "merge");
    }

    [Fact]
    public void FindingBaselineProbeFixtureGit_ServesSetupAndMatchesRealGit()
    {
        AssertParity(() =>
        {
            using var fixture = FindingBaselineProbeFixture.Create();
            return Snapshot(fixture.Root, "main", "goal/finding-baseline");
        }, ["init", "config-set", "config-set", "add-all", "commit-message", "checkout-new",
            "add-all", "commit-message"]);
    }

    [Fact]
    public void RepositoryFixtureGit_ServesSetupAndMatchesRealGit()
    {
        AssertParity(() =>
        {
            using var fixture = new GitTrackedEditsProbeTests.RepositoryFixture();
            return Snapshot(fixture.Root, "main");
        }, ["init", "rev-parse-metadata", "config-set", "config-set", "config-set", "add-paths", "commit-message"]);
    }

    private static void AssertParity(Func<string[]> sequence, string[] expectedShapes, params string[] expectedFallbacks)
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Real Git inherits the gate's identity overrides. Give both replays the fixture's local identity.
        var inheritedIdentity = GitIdentityVariables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in GitIdentityVariables)
                Environment.SetEnvironmentVariable(name, null);

            string[] routed;
            using (var observation = InProcessGitFunnel.Observe())
            {
                routed = sequence();
                Assert.Equal(expectedShapes, observation.Served);
                if (expectedFallbacks.Length == 0)
                    Assert.Empty(observation.Launched);
                foreach (var fallback in expectedFallbacks)
                    Assert.Contains(fallback, observation.Launched);
            }

            using var realOnly = InProcessGitFunnel.Observe(realOnly: true);
            Assert.Equal(sequence(), routed);
            Assert.Empty(realOnly.Served);
        }
        finally
        {
            foreach (var (name, value) in inheritedIdentity)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static string[] Snapshot(string repo, params string[] branches)
    {
        // Tree IDs retain file contents and modes. The graph retains parent relationships without timestamp-dependent commit IDs.
        var state = new List<string>
        {
            RealGit(repo, "symbolic-ref", "--short", "HEAD"),
            RealGit(repo, "for-each-ref", "--format=%(refname)", "refs/heads"),
            RealGit(repo, "ls-files", "--stage"),
            RealGit(repo, "diff", "--no-ext-diff", "--binary"),
            RealGit(repo, "config", "--local", "--list").Replace(repo, "<repo>", StringComparison.OrdinalIgnoreCase)
        };
        foreach (var branch in branches)
            state.Add(RealGit(repo, "log", "--graph", "--topo-order", "--format=%T%x09%an%x09%ae%x09%cn%x09%ce%x09%B", branch));
        return state.ToArray();
    }

    private static string RealGit(string repo, params string[] args)
    {
        var result = GitCli.RunDirect(repo, args);
        Assert.True(result.Succeeded && !result.DrainTimedOut, result.Error);
        return result.Output.ReplaceLineEndings("\n").TrimEnd('\n');
    }
}
