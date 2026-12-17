using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;
using static CandidateMergeBaseResolverParityTests;

[Collection("IsolatedProcessSpawningShardF")]
public sealed class CandidateMergeBaseResolverCallerTests
{
    private const string IntegrationBranch = "trunk";

    [Fact]
    public void CandidateRead_MatchesGit()
    {
        using var repo = new Repository();
        var (worktree, head, trunk) = CreateFixture(repo);
        var (resolved, expected) = ReadGitMergeBase(worktree, IntegrationBranch);
        Assert.True(resolved);
        Assert.NotEqual(trunk, expected);
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");

        var candidate = TickTestImpactPlanMemo.Candidate.Read(worktree, IntegrationBranch);
        var totals = window.Close();

        Assert.Equal(new TickTestImpactPlanMemo.Candidate(worktree, head, trunk, expected), candidate);
        Assert.Equal(0, totals.Total.Launches);
    }

    [Fact]
    public void CandidateRead_SuppliedMergeBase_IsReturnedUnchanged()
    {
        using var repo = new Repository();
        var (worktree, head, trunk) = CreateFixture(repo, unrelated: true);
        Assert.False(GoalWorktrees.TryResolveCandidateMergeBase(worktree, IntegrationBranch, out _));
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");

        var candidate = TickTestImpactPlanMemo.Candidate.Read(worktree, IntegrationBranch, trunk);
        var totals = window.Close();

        Assert.Equal(new TickTestImpactPlanMemo.Candidate(worktree, head, trunk, trunk), candidate);
        Assert.Equal(0, totals.Total.Launches);
    }

    [Fact]
    public void CandidateRead_NoMergeBase_ReturnsNull()
    {
        using var repo = new Repository();
        var (worktree, _, _) = CreateFixture(repo, unrelated: true);
        Assert.False(GoalWorktrees.TryResolveCandidateMergeBase(worktree, IntegrationBranch, out _));
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");

        var candidate = TickTestImpactPlanMemo.Candidate.Read(worktree, IntegrationBranch);
        var totals = window.Close();

        Assert.Null(candidate);
        Assert.Equal(1, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["merge-base"].Launches);
    }

    [Fact]
    public void ReadMainRevision_MatchesGit()
    {
        using var repo = new Repository();
        var (worktree, head, _) = CreateFixture(repo);
        var workspace = OrchestratorWorkspace.ForDirectory(repo.Root) with { IntegrationBranch = IntegrationBranch };
        var (resolved, expected) = ReadGitMergeBase(worktree, workspace.IntegrationBranch);
        Assert.True(resolved);
        Assert.NotEqual(head, expected);
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");

        var revision = PreTesterGuardSelections.ReadMainRevision(worktree, workspace);
        var totals = window.Close();

        Assert.Equal(expected, revision);
        Assert.Equal(0, totals.Total.Launches);
    }

    [Fact]
    public void ReadMainRevision_NoMergeBase_Throws()
    {
        using var repo = new Repository();
        var (worktree, _, _) = CreateFixture(repo, unrelated: true);
        var workspace = OrchestratorWorkspace.ForDirectory(repo.Root) with { IntegrationBranch = IntegrationBranch };
        Assert.False(GoalWorktrees.TryResolveCandidateMergeBase(worktree, workspace.IntegrationBranch, out _));
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("tick");

        var exception = Assert.Throws<InvalidDataException>(() => PreTesterGuardSelections.ReadMainRevision(worktree, workspace));
        var totals = window.Close();

        Assert.Equal("Pre-Tester changed-file guards could not resolve the candidate merge base.", exception.Message);
        Assert.Equal(1, totals.TreeContentFallbacks);
        Assert.Equal(1, totals.Subcommands["merge-base"].Launches);
    }

    [Fact]
    public void ReadMainRevision_NullWorkspace_ReturnsFixtureValue() =>
        Assert.Equal("fixture-main-revision", PreTesterGuardSelections.ReadMainRevision(string.Empty, workspace: null));

    private static (string Worktree, string Head, string Trunk) CreateFixture(Repository repo, bool unrelated = false)
    {
        var seed = repo.Run("rev-parse", "HEAD").Trim();
        var tree = repo.Run("rev-parse", "HEAD^{tree}").Trim();
        var trunk = WriteCommit(repo, tree, 1, "configured trunk", seed);
        var head = WriteCommit(repo, tree, 2, "candidate", unrelated ? [] : [seed]);
        repo.Run("branch", IntegrationBranch, trunk);
        repo.Run("branch", "main", head);
        return (AddWorktree(repo, head), head, trunk);
    }
}
