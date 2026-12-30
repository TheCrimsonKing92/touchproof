using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using GitLaunches = GoalRepositoryWorktreeProvisionerFixtureSeedTests.GitLaunches;

[Collection(CommitPairReadMemoGitConfigCollection.Name)]
public sealed class CandidateIdentityGitLaunchBudgetTests
{
    // Warmup fills the commit-pair and base-closure memos. Only a scanner decline
    // launches Git status on the warm path.
    private const int WarmCandidateIdentityLaunches = 1;
    private const string Manifest = """
        {
          "version": 1,
          "engine": { "enforceStructuralCoverage": false },
          "checks": [{ "name": "fixture check", "type": "command", "command": "git", "arguments": ["diff", "--check"] }]
        }
        """;

    [Fact]
    public void WarmCandidate_MemoMissAndHit_AddNoGitLaunches()
    {
        using var gitConfig = CommitFactMemoRepository.UseDefaultGitConfig();
        using var policy = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        using var fixture = new WorktreeTreeDigestFixture();
        using var xdgConfig = new FixtureXdgConfigScope(fixture.Root);
        File.WriteAllText(Path.Combine(fixture.Root, "acceptance-manifest.json"), Manifest);
        fixture.Git("checkout", "-b", "fixture-candidate");
        File.AppendAllText(Path.Combine(fixture.Repo, "tracked.txt"), "candidate\n");
        fixture.Git("add", "tracked.txt");
        fixture.Git("commit", "-m", "Change candidate");

        string[] directComputeCommands = [];
        string[] memoComputeCommands = [];
        var calls = 0;

        string Direct(string root, IReadOnlyList<string> files)
        {
            using var launches = new GitLaunches();
            var identity = GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(root, files, fixture.Root);
            directComputeCommands = launches.Commands;
            return identity;
        }

        var memo = new CandidateManifestIdentityMemo((root, files, home) =>
        {
            using var launches = new GitLaunches();
            calls++;
            var identity = GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(root, files, home);
            memoComputeCommands = launches.Commands;
            return identity;
        }, fixture.ReadEnvironment);

        var (_, warmupCommands) = Measure("warmup", Direct, null);
        Assert.DoesNotContain("merge-base", warmupCommands);
        var (baseline, baselineCommands) = Measure("manifest memo bypass", Direct, null);
        var (miss, missCommands) = Measure("memo miss", null, memo);
        var (hit, hitCommands) = Measure("memo hit", null, memo);

        Assert.DoesNotContain("merge-base", baselineCommands.Concat(missCommands).Concat(hitCommands));
        Assert.DoesNotContain("diff", baselineCommands);
        Assert.DoesNotContain("patch-id", baselineCommands);
        Assert.InRange(baselineCommands.Length, 0, WarmCandidateIdentityLaunches);
        Assert.InRange(missCommands.Length, 0, WarmCandidateIdentityLaunches);
        Assert.InRange(hitCommands.Length, 0, WarmCandidateIdentityLaunches);
        Assert.Equal(baseline, miss);
        Assert.Equal(baseline, hit);
        Assert.True(calls == 1, $"Expected one effective plan computation, observed {calls}. " +
            WorktreeChangeSetScanner.LastDeclineReason);

        // Subtract only effective plan launches so a cheaper plan cannot hide a key-read launch.
        var candidateLaunches = baselineCommands.Length - directComputeCommands.Length;
        Assert.Equal(candidateLaunches, missCommands.Length - memoComputeCommands.Length);
        Assert.Equal(candidateLaunches, hitCommands.Length);

        (CandidateIdentity Identity, string[] Commands) Measure(string phase,
            Func<string, IReadOnlyList<string>, string>? manifestIdentity, CandidateManifestIdentityMemo? candidateMemo)
        {
            using var launches = new GitLaunches();
            var identity = ReadCandidate(manifestIdentity, candidateMemo);
            var commands = launches.Commands;
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"GitLaunches {phase} = {commands.Length}: {string.Join(", ", commands)}");
            return (identity, commands);
        }

        CandidateIdentity ReadCandidate(Func<string, IReadOnlyList<string>, string>? manifestIdentity,
            CandidateManifestIdentityMemo? memo)
        {
            Assert.True(GoalWorktrees.TryComputeCandidateIdentity(fixture.Repo, "fixture-main", out var identity,
                out var failure, manifestIdentity, fixture.Root, memo), failure);
            return Assert.IsType<CandidateIdentity>(identity);
        }
    }

    [Fact]
    public void RepeatedIdentity_UnchangedCommitPair_LaunchesNoDiffOrPatchId()
    {
        using var gitConfig = CommitFactMemoRepository.UseDefaultGitConfig();
        using var fixture = new WorktreeTreeDigestFixture();
        using var xdgConfig = new FixtureXdgConfigScope(fixture.Root);
        fixture.Git("checkout", "-b", "fixture-candidate");
        CommitCandidateChange(fixture, "initial candidate\n");

        CandidateIdentity first;
        using (var cold = new GitLaunches())
        {
            first = ReadIdentity(fixture);
            Assert.Equal(1, cold.Commands.Count(command => command == "diff"));
            Assert.Single(cold.Commands, command => command == "patch-id");
        }

        using var warm = new GitLaunches();
        Assert.Equal(first, ReadIdentity(fixture));
        Assert.DoesNotContain("diff", warm.Commands);
        Assert.DoesNotContain("patch-id", warm.Commands);
    }

    [Fact]
    public void NewCandidateCommit_RelaunchesDiffAndPatchId_ChangesPatchId()
    {
        using var gitConfig = CommitFactMemoRepository.UseDefaultGitConfig();
        using var fixture = new WorktreeTreeDigestFixture();
        using var xdgConfig = new FixtureXdgConfigScope(fixture.Root);
        fixture.Git("checkout", "-b", "fixture-candidate");
        CommitCandidateChange(fixture, "initial candidate\n");
        var first = ReadIdentity(fixture);

        using (var warm = new GitLaunches())
        {
            Assert.Equal(first, ReadIdentity(fixture));
            Assert.DoesNotContain("diff", warm.Commands);
            Assert.DoesNotContain("patch-id", warm.Commands);
        }

        CommitCandidateChange(fixture, "new candidate content\n");
        using var launches = new GitLaunches();
        var updated = ReadIdentity(fixture);

        Assert.Equal(1, launches.Commands.Count(command => command == "diff"));
        Assert.Single(launches.Commands, command => command == "patch-id");
        Assert.Matches("^[0-9a-fA-F]{40}$", updated.PatchId);
        Assert.NotEqual(first.PatchId, updated.PatchId);
    }

    [Fact]
    public void IgnoredRevisionOperandPaths_PreserveGitDiffDisambiguation()
    {
        using var gitConfig = CommitFactMemoRepository.UseDefaultGitConfig();
        using var fixture = new WorktreeTreeDigestFixture();
        using var xdgConfig = new FixtureXdgConfigScope(fixture.Root);
        fixture.Git("checkout", "-b", "fixture-candidate");
        CommitCandidateChange(fixture, "initial candidate\n");

        var head = fixture.Git("rev-parse", "--verify", "HEAD").Trim();
        var info = Directory.CreateDirectory(Path.Combine(fixture.Repo, ".git", "info"));
        File.AppendAllText(Path.Combine(info.FullName, "exclude"), $"\n/{head}\n/HEAD\n");
        var resolvedPath = Path.Combine(fixture.Repo, head);
        File.WriteAllText(resolvedPath, "ignored");
        var expected = ReadIdentity(fixture);

        File.Delete(resolvedPath);
        Assert.Equal(expected, ReadIdentity(fixture));
        using (var warm = new GitLaunches())
        {
            Assert.Equal(expected, ReadIdentity(fixture));
            Assert.DoesNotContain("diff", warm.Commands);
            Assert.DoesNotContain("patch-id", warm.Commands);
        }

        File.WriteAllText(Path.Combine(fixture.Repo, "HEAD"), "ignored");
        using var ambiguous = new GitLaunches();
        Assert.False(GoalWorktrees.TryComputeCandidateIdentity(fixture.Repo, "fixture-main", out var identity,
            out var failure, static (_, _) => "fixture-manifest"));
        Assert.Null(identity);
        Assert.Equal("changed-files-unavailable", failure);
        Assert.Single(ambiguous.Commands, command => command == "diff");
        Assert.DoesNotContain("patch-id", ambiguous.Commands);
    }

    [Fact]
    public void RepositoryAttributes_ChangedAfterWarmup_RelaunchDiffAndPatchId()
    {
        using var gitConfig = CommitFactMemoRepository.UseDefaultGitConfig();
        using var fixture = new WorktreeTreeDigestFixture();
        using var xdgConfig = new FixtureXdgConfigScope(fixture.Root);
        AssertAttributesChangeRelaunches(fixture, Path.Combine(fixture.Repo, ".git", "info", "attributes"), expectedDiffLaunches: 2);
    }

    [Fact]
    public void DefaultUserAttributes_AddedAfterWarmup_RelaunchDiffAndPatchId()
    {
        using var gitConfig = CommitFactMemoRepository.UseDefaultGitConfig();
        using var fixture = new WorktreeTreeDigestFixture();
        using var xdgConfig = new FixtureXdgConfigScope(fixture.Root);
        AssertAttributesChangeRelaunches(fixture, Path.Combine(fixture.Root, "git", "attributes"), expectedDiffLaunches: 2);
    }

    [Fact]
    public void IgnoredNestedAttributes_AddedAfterWarmup_RelaunchDiffAndPatchId()
    {
        using var gitConfig = CommitFactMemoRepository.UseDefaultGitConfig();
        using var fixture = new WorktreeTreeDigestFixture();
        using var xdgConfig = new FixtureXdgConfigScope(fixture.Root);
        var ignoredDirectory = Directory.CreateDirectory(Path.Combine(fixture.Repo, "ignored")).FullName;
        const string trackedPath = "ignored/tracked.txt";
        fixture.Git("mv", "tracked.txt", trackedPath);
        fixture.Git("commit", "-m", "Move tracked file under ignored directory");

        AssertAttributesChangeRelaunches(fixture, Path.Combine(ignoredDirectory, ".gitattributes"), expectedDiffLaunches: 1, trackedPath);
    }

    private static void AssertAttributesChangeRelaunches(WorktreeTreeDigestFixture fixture, string attributesPath, int expectedDiffLaunches,
        string trackedPath = "tracked.txt")
    {
        fixture.Git("checkout", "-b", "fixture-candidate");
        CommitCandidateChange(fixture, "initial candidate\n", trackedPath);
        var first = ReadIdentity(fixture);

        using (var warm = new GitLaunches())
        {
            Assert.Equal(first, ReadIdentity(fixture));
            Assert.DoesNotContain("diff", warm.Commands);
            Assert.DoesNotContain("patch-id", warm.Commands);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(attributesPath)!);
        File.WriteAllText(attributesPath, "tracked.txt -diff\n");

        using var launches = new GitLaunches();
        var updated = ReadIdentity(fixture);
        Assert.Equal(expectedDiffLaunches, launches.Commands.Count(command => command == "diff"));
        Assert.Single(launches.Commands, command => command == "patch-id");
        Assert.Matches("^[0-9a-fA-F]{40}$", updated.PatchId);
        Assert.NotEqual(first.PatchId, updated.PatchId);
    }

    private static void CommitCandidateChange(WorktreeTreeDigestFixture fixture, string content, string trackedPath = "tracked.txt")
    {
        File.AppendAllText(Path.Combine(fixture.Repo, trackedPath), content);
        fixture.Git("add", "--update", "--", trackedPath);
        fixture.Git("commit", "-m", content.TrimEnd());
    }

    private static CandidateIdentity ReadIdentity(WorktreeTreeDigestFixture fixture)
    {
        Assert.True(GoalWorktrees.TryComputeCandidateIdentity(fixture.Repo, "fixture-main", out var identity,
            out var failure, static (_, _) => "fixture-manifest"), failure);
        return Assert.IsType<CandidateIdentity>(identity);
    }

    private sealed class FixtureXdgConfigScope : IDisposable
    {
        private readonly string? previous = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        private readonly string? previousSystemAttributes = Environment.GetEnvironmentVariable("GIT_ATTR_NOSYSTEM");

        internal FixtureXdgConfigScope(string directory)
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", directory);
            // The fixture disables system attributes in Git children. Match that setting on hosts
            // that discover the file through Git itself.
            if (!OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("GIT_ATTR_NOSYSTEM", "1");
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previous);
            if (!OperatingSystem.IsWindows())
                Environment.SetEnvironmentVariable("GIT_ATTR_NOSYSTEM", previousSystemAttributes);
        }
    }
}
