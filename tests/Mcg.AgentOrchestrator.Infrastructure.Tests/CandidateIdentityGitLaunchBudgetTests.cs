using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using GitLaunches = GoalRepositoryWorktreeProvisionerFixtureSeedTests.GitLaunches;

public sealed class CandidateIdentityGitLaunchBudgetTests
{
    // Warmup fills the merge-base and base-closure memos. The warm path launches
    // diff (paths), diff (patch), patch-id and, on scanner decline, status.
    private const int WarmCandidateIdentityLaunches = 4;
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
        using var policy = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        using var fixture = new WorktreeTreeDigestFixture();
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
        Assert.Single(warmupCommands, command => command == "merge-base");
        var (baseline, baselineCommands) = Measure("manifest memo bypass", Direct, null);
        var (miss, missCommands) = Measure("memo miss", null, memo);
        var (hit, hitCommands) = Measure("memo hit", null, memo);

        Assert.DoesNotContain("merge-base", baselineCommands.Concat(missCommands).Concat(hitCommands));
        Assert.Equal(2, baselineCommands.Count(command => command == "diff"));
        Assert.Single(baselineCommands, command => command == "patch-id");
        Assert.InRange(baselineCommands.Length, 3, WarmCandidateIdentityLaunches);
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
}
