using Mcg.AgentOrchestrator.Infrastructure;

using static LandingExecutorGitFixture;

[Xunit.Collection("IsolatedProcessSpawningShardE")]
public sealed class GoalOwnedLinesPatchEquivalenceTests : HostCapacityBoundTestBase
{
    [Xunit.Fact]
    public void ConflictResolutionPreservingGoalLinesIsEquivalent()
    {
        var fixture = CreateConflictFixture(changeGoalLine: false);
        try
        {
            Assert.True(GoalWorktrees.TryComputePatchEquivalence(
                fixture.Repository, fixture.OldHead, fixture.NewHead, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default,
                out var evidence, out var refusal), refusal);
            Assert.Contains("goal-owned lines", evidence, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(fixture.Repository);
        }
    }

    [Xunit.Fact]
    public void ConflictResolutionEditingGoalLineKeepsNotCleanRefusal()
    {
        var fixture = CreateConflictFixture(changeGoalLine: true);
        try
        {
            Assert.False(GoalWorktrees.TryComputePatchEquivalence(
                fixture.Repository, fixture.OldHead, fixture.NewHead, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default,
                out _, out var refusal));
            Assert.Equal($"integration-merge-not-clean; merge={fixture.NewHead}", refusal);
        }
        finally
        {
            TryDeleteDirectory(fixture.Repository);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void LinearReplay_PreservesEvidenceAndMergeBaseBudget(bool replace)
    {
        var repo = CreateGitRepository();
        try
        {
            ReadGit(repo, "checkout", "-b", "candidate-old");
            File.WriteAllText(Path.Combine(repo, "goal.txt"), "goal\n");
            ReadGit(repo, "add", "goal.txt");
            ReadGit(repo, "commit", "-m", "goal");
            var oldHead = ReadGit(repo, "rev-parse", "HEAD");
            if (replace)
            {
                // Override a commit outside the ranges to force Git without changing the patches.
                ReadGit(repo, "commit", "--allow-empty", "-m", "side");
                ReadGit(repo, "replace", "--graft", "HEAD");
            }
            ReadGit(repo, "checkout", "main");
            File.WriteAllText(Path.Combine(repo, "integration.txt"), "main\n");
            ReadGit(repo, "add", "integration.txt");
            ReadGit(repo, "commit", "-m", "advance main");
            ReadGit(repo, "checkout", "-b", "candidate-new");
            ReadGit(repo, "cherry-pick", oldHead);
            var newHead = ReadGit(repo, "rev-parse", "HEAD");
            var oldBase = ReadGit(repo, "merge-base", "refs/heads/main", oldHead);
            var newBase = ReadGit(repo, "merge-base", "refs/heads/main", newHead);
            using var census = GitLaunchWindowCensus.Install();
            using var window = census.OpenWindow("linear");

            Assert.True(GoalWorktrees.TryComputePatchEquivalence(repo, oldHead, newHead, "main",
                out var evidence, out var refusal), refusal);
            var totals = window.Close();

            Assert.Equal($"range-diff {oldBase}..{oldHead} vs {newBase}..{newHead}: 1/1 commits have identical patch ids in order", evidence);
            if (replace)
                Assert.Equal(2, totals.Subcommands["merge-base"].Launches);
            else
                Assert.False(totals.Subcommands.ContainsKey("merge-base"));
        }
        finally
        {
            TryDeleteDirectory(repo);
        }
    }

    internal static (string Repository, string OldHead, string NewHead) CreateConflictFixture(bool changeGoalLine)
    {
        var repo = CreateGitRepository();
        ReadGit(repo, "config", "core.autocrlf", "false");
        var path = Path.Combine(repo, "src", "Help.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "a\nb\nc\nd\n");
        ReadGit(repo, "add", "src/Help.cs");
        ReadGit(repo, "commit", "-m", "Add help fixture");

        ReadGit(repo, "checkout", "-b", "candidate-old");
        File.WriteAllText(path, "a\nb-goal\nc\nd\n");
        ReadGit(repo, "add", "src/Help.cs");
        ReadGit(repo, "commit", "-m", "Edit goal line");
        var oldHead = ReadGit(repo, "rev-parse", "HEAD");

        ReadGit(repo, "checkout", "main");
        File.WriteAllText(path, "a\nb\nc-main\nd\n");
        ReadGit(repo, "add", "src/Help.cs");
        ReadGit(repo, "commit", "-m", "Edit adjacent main line");
        ReadGit(repo, "checkout", "candidate-old");
        var merge = GitCli.Run(repo, "merge", "--no-ff", "main");
        Assert.False(merge.Succeeded, "Adjacent edits must conflict in this fixture.");
        File.WriteAllText(path, changeGoalLine
            ? "a\nb-goal-edited\nc-main\nd\n"
            : "a\nb-goal\nc-main\nd\n");
        ReadGit(repo, "add", "src/Help.cs");
        ReadGit(repo, "commit", "--no-edit");
        return (repo, oldHead, ReadGit(repo, "rev-parse", "HEAD"));
    }
}
