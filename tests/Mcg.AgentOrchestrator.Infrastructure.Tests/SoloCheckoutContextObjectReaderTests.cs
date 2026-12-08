using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static GitWorkspaceLaunchFixture;

// Parallel-safe: every checkout is test-owned and launch recording is scoped to the synchronous call.
public sealed class SoloCheckoutContextObjectReaderTests
{
    [Fact]
    public void ReadContextMatchesGitWithoutLaunchingGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var (repo, goal, worktree, revisions, baseline) = CreateDivergedWorktree(fixture);

        Assert.Equal(baseline, AssertReadContext(repo, goal, worktree, revisions).BaselineSha);
    }

    [Fact]
    public void PackedObjectsReadContextMatchesGitWithoutLaunchingGit()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var (repo, goal, worktree, revisions, baseline) = CreateDivergedWorktree(fixture);
        var objects = Path.Combine(CommonDirectory(worktree), "objects");
        string[] commits = [revisions.BranchRevision!, revisions.MainRevision!, baseline];
        foreach (var commit in commits)
            Assert.True(File.Exists(Path.Combine(objects, commit[..2], commit[2..])));

        Git(repo, "repack", "-adq");
        Git(repo, "prune-packed");
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(objects, "pack"), "*.idx"));
        foreach (var commit in commits)
            Assert.False(File.Exists(Path.Combine(objects, commit[..2], commit[2..])));

        Assert.Equal(baseline, AssertReadContext(repo, goal, worktree, revisions).BaselineSha);
    }

    [Fact]
    public void CrissCrossMergeBasesFallBackToTwoGitReads()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var (repo, goal, worktree, revisions, _) = CreateDivergedWorktree(fixture);
        WriteCommit(fixture, repo, "merge", "--no-ff", "--no-edit", revisions.BranchRevision!);
        WriteCommit(fixture, worktree, "merge", "--no-ff", "--no-edit", revisions.MainRevision!);
        var merged = ReadGitPair(worktree);
        var bases = Git(worktree, "merge-base", "--all", merged.BranchRevision!, merged.MainRevision!)
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[] { revisions.BranchRevision, revisions.MainRevision }.Order(), bases.Order());

        AssertReadContext(repo, goal, worktree, merged with { MainRevision = revisions.MainRevision });
        AssertReadContext(repo, goal, worktree, merged, "rev-parse", "merge-base");
    }

    [Fact]
    public void AbbreviatedRevisionFallsBackToTwoGitReads()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var (repo, goal, worktree, revisions, _) = CreateDivergedWorktree(fixture);
        var abbreviated = Git(worktree, "rev-parse", "--short=12", revisions.BranchRevision!);
        Assert.True(abbreviated.Length < revisions.BranchRevision!.Length);
        Assert.Equal(revisions.BranchRevision, Git(worktree, "rev-parse", abbreviated));

        AssertReadContext(repo, goal, worktree, revisions);
        AssertReadContext(repo, goal, worktree, revisions with { BranchRevision = abbreviated }, "rev-parse", "merge-base");
    }

    [Fact]
    public async Task RepositoryCheckoutCorroborationReadsContextWithoutLaunchingGit()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true);
        fixture.Record(fixture.Summary);
        Assert.Null(GoalWorktrees.TryResolve(fixture.Repo, fixture.Goal.Id));

        using var launches = new Recording();
        var actual = ReadCorroboration();
        Assert.Equal(0, launches.Close([]));

        // An empty replace-ref directory disables raw ancestry without replacing any object.
        Directory.CreateDirectory(Path.Combine(CommonDirectory(fixture.Repo), "refs", "replace"));
        var expected = ReadCorroboration();
        Assert.True(expected);
        Assert.Equal(expected, actual);

        bool ReadCorroboration() => SoloAcceptanceFailureHandler.HasVerifiedSoloCorroboration(
            fixture.Goal, fixture.Summary, fixture.Repo, "main", _ => null, _ => null);
    }

    private static (string Repo, Goal Goal, string Worktree, GateReadyCandidateRevisionPair Revisions, string Baseline)
        CreateDivergedWorktree(GitWorkspaceLaunchFixture fixture)
    {
        var repo = fixture.CreateRepository();
        Git(repo, "config", "user.name", "Launch Tests");
        Git(repo, "config", "user.email", "launch@example.test");
        var goal = new AgentOrchestratorKernel().CreateGoal("Read the solo checkout context");
        var worktree = GoalWorktrees.Ensure(repo, goal.Id);
        var baseline = Git(repo, "rev-parse", "HEAD");

        CommitFile(worktree, "goal.txt");
        CommitFile(repo, "main.txt");
        var revisions = ReadGitPair(worktree);
        Assert.NotEqual(revisions.BranchRevision, revisions.MainRevision);
        Assert.NotEqual(baseline, revisions.BranchRevision);
        Assert.NotEqual(baseline, revisions.MainRevision);
        return (repo, goal, worktree, revisions, baseline);

        void CommitFile(string directory, string file)
        {
            File.WriteAllText(Path.Combine(directory, file), file);
            Git(directory, "add", file);
            WriteCommit(fixture, directory, "commit", "-m", $"Add {file}");
        }
    }

    // A persistent core.hooksPath makes the shared ref-store reader decline this checkout.
    private static void WriteCommit(GitWorkspaceLaunchFixture fixture, string directory, params string[] args) =>
        Git(directory, ["-c", "commit.gpgSign=false", "-c", "core.hooksPath=" + Path.Combine(fixture.Root, "no-hooks"), .. args]);

    private static GateReadyCandidateRevisionPair ReadGitPair(string worktree) =>
        new(Git(worktree, "rev-parse", "HEAD"), Git(worktree, "rev-parse", "main^{commit}"));

    private static SoloAcceptanceConsumptionContext AssertReadContext(string repo, Goal goal, string worktree,
        GateReadyCandidateRevisionPair revisions, params string[] expectedCommands)
    {
        var branch = revisions.BranchRevision!;
        var main = revisions.MainRevision!;
        var expected = new SoloAcceptanceConsumptionContext(branch, main,
            Git(worktree, "rev-parse", $"{branch}^{{tree}}"), Git(worktree, "merge-base", branch, main));

        using var launches = new Recording();
        var actual = SoloAcceptanceFailureHandler.ReadContext(goal, repo, revisions);
        launches.Close(expectedCommands);
        Assert.Equal(expected, actual);
        return expected;
    }
}
