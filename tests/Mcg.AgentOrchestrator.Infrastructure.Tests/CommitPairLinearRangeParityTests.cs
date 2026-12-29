using Mcg.AgentOrchestrator.Infrastructure;
using Fixture = GitRefFileResolverParityTests.Fixture;

[Collection(CommitPairReadMemoGitConfigCollection.Name)]
public sealed class CommitPairLinearRangeParityTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(16)]
    [InlineData(17)]
    public void LooseRange_MatchesGitAndLaunchesOnlyBeyondSixteenCommits(int length)
    {
        using var fixture = new Fixture();
        var baseline = fixture.Oracle("HEAD");
        var tip = Advance(fixture, length);
        Assert.Equal(16, LinearCommitPairReader.MaximumLinearCommits);
        AssertRange(fixture, baseline, tip, length <= 16 ? length : null);
        AssertMatchesGit(fixture, baseline, tip, expectLaunch: length > 16);
    }

    [Fact]
    public void PackedRange_ProvesBothStepsWithoutLaunching()
    {
        using var fixture = new Fixture();
        var baseline = fixture.Oracle("HEAD");
        var middle = Advance(fixture, 1);
        var tip = Advance(fixture, 1);
        fixture.Git("repack", "-a", "-d");
        fixture.Git("prune-packed");
        foreach (var id in new[] { baseline, middle, tip })
            Assert.False(File.Exists(Path.Combine(fixture.Repo, ".git", "objects", id[..2], id[2..])));

        AssertRange(fixture, baseline, tip, 2);
        AssertMatchesGit(fixture, baseline, tip, expectLaunch: false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MergedAndDivergentBranches_DeclineAndMatchGit(bool merge)
    {
        using var fixture = new Fixture();
        var fork = fixture.Oracle("HEAD");
        fixture.Git("commit", "--allow-empty", "-m", "main branch");
        var main = fixture.Oracle("HEAD");
        fixture.Git("checkout", "-b", "side", fork);
        fixture.Git("commit", "--allow-empty", "-m", "side branch");
        var side = fixture.Oracle("HEAD");
        Assert.NotEqual(main, side);
        if (merge)
        {
            fixture.Git("checkout", "fixture-main");
            fixture.Git("merge", "--no-ff", "--no-edit", "side");
        }

        var baseline = merge ? fork : main;
        var tip = merge ? fixture.Oracle("HEAD") : side;
        AssertRange(fixture, baseline, tip, null);
        AssertMatchesGit(fixture, baseline, tip, expectLaunch: true, expectedMerges: merge ? 1 : 0);
    }

    [Fact]
    public void Sha256Edge_UsesGit()
    {
        using var fixture = new Fixture(sha256: true);
        var baseline = fixture.Oracle("HEAD");
        var tip = Advance(fixture, 1);
        AssertRange(fixture, baseline, tip, null);
        AssertMatchesGit(fixture, baseline, tip, expectLaunch: true);
    }

    [Fact]
    public void ReplacedParent_RespectsGitHistoryOverride()
    {
        using var fixture = new Fixture();
        var root = fixture.Oracle("HEAD");
        var baseline = Advance(fixture, 1);
        var parent = Advance(fixture, 1);
        var tip = Advance(fixture, 1);
        fixture.Git("replace", "--graft", parent, root);
        AssertMatchesGit(fixture, baseline, tip, expectLaunch: true);
    }

    [Fact]
    public void MissingBaseline_DeclinesEvenForEqualIdsAndPreservesGitFailures()
    {
        using var fixture = new Fixture();
        var missing = new string('a', 40);
        var tip = fixture.Oracle("HEAD");
        AssertRange(fixture, missing, missing, null);
        AssertRange(fixture, missing, tip, null);
        AssertMatchesGit(fixture, missing, tip, expectLaunch: true, expectFailure: true);
    }

    private static string Advance(Fixture fixture, int length)
    {
        for (var i = 0; i < length; i++)
            fixture.Git("commit", "--allow-empty", "-m", $"step {i}");
        return fixture.Oracle("HEAD");
    }

    private static void AssertRange(Fixture fixture, string baseline, string tip, int? expectedLength)
    {
        var proven = LinearCommitPairReader.TryProveLinearRange(
            Path.Combine(fixture.Repo, ".git"), baseline, tip, out var count);
        Assert.Equal(expectedLength.HasValue, proven);
        if (proven) Assert.Equal(expectedLength.GetValueOrDefault(), count);
    }

    private static void AssertMatchesGit(Fixture fixture, string baseline, string tip, bool expectLaunch,
        int expectedMerges = 0, bool expectFailure = false)
    {
        var repo = fixture.Repo;
        var expectedBase = GitCli.RunDirect(repo, "merge-base", baseline, tip);
        var expectedCount = GitCli.RunDirect(repo, "rev-list", "--merges", "--count", $"{baseline}..{tip}");
        Assert.Equal(!expectFailure, expectedBase.Succeeded);
        Assert.Equal(!expectFailure, expectedCount.Succeeded);

        using var launches = new GoalRepositoryWorktreeProvisionerFixtureSeedTests.GitLaunches();
        var memo = new CommitPairReadMemo(8);
        var mergeBase = memo.MergeBase(repo, baseline, tip);
        var count = memo.MergeCommitCount(repo, baseline, tip);
        if (expectFailure)
        {
            Assert.Equal(expectedBase.ExitCode, Assert.IsType<GitCli.GitResult>(mergeBase.UncacheableCommand).ExitCode);
            Assert.Equal(expectedCount.ExitCode, Assert.IsType<GitCli.GitResult>(count.UncacheableCommand).ExitCode);
        }
        else
        {
            Assert.Null(mergeBase.UncacheableCommand);
            Assert.Null(count.UncacheableCommand);
            Assert.Equal(expectedBase.Output.Trim(), mergeBase.Value);
            Assert.Equal(expectedCount.Output.Trim(), count.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(expectedMerges, count.Value);
        }

        if (expectLaunch) Assert.NotEmpty(launches.Commands);
        else Assert.Empty(launches.Commands);
    }
}
