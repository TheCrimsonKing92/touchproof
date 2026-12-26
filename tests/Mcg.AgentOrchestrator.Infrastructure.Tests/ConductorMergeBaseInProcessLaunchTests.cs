using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;
using static ConductorConflictIntegrationRecordTests;

// Parallel-safe: each case owns its repository and the launch observer scopes counts to this execution.
public sealed class ConductorMergeBaseInProcessLaunchTests
{
    [Fact]
    public void CurrentAndCleanMergeAvoidMergeBase()
    {
        using var git = new AdditiveConflictGitFixture();
        Assert.Equal(DeveloperBranchIntegrationStatus.Conflict, Dispatch(git).Status);
        Git(git.Worktree, "reset", "--hard", git.MainHead);
        var current = Dispatch(git);
        Assert.Equal(DeveloperBranchIntegrationStatus.Current, current.Status);
        Assert.Contains("already current with main", current.Message);

        Git(git.Repository, "commit", "--allow-empty", "-m", "Advance main");
        var main = Git(git.Repository, "rev-parse", "HEAD").Trim();
        var integrated = Dispatch(git);
        Assert.Equal(DeveloperBranchIntegrationStatus.Integrated, integrated.Status);
        Assert.Equal(git.MainHead, integrated.OriginalCandidateSha);
        Assert.Equal(main, integrated.IntegratedMainSha);
        Assert.Equal(Git(git.Worktree, "rev-parse", "HEAD").Trim(), integrated.ResultingCandidateSha);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostMergeNegativeOrFailedAncestryBlocksDispatch(bool commandFailure)
    {
        using var git = new AdditiveConflictGitFixture();
        using var realGit = InProcessGitFunnel.Observe(realOnly: true);
        Git(git.Worktree, "reset", "--hard", git.MainHead + "^");
        var hooks = Directory.CreateDirectory(Path.Combine(git.Repository, ".git", "hooks"));
        // Use the default hooks directory because core.hooksPath disables in-process ancestry.
        // A missing replacement forces the post-merge git fallback to fail reading main.
        var action = commandFailure
            ? "refs=\"$(git rev-parse --git-common-dir)/refs/replace\"\nmkdir -p \"$refs\"\n" +
              $"echo {new string('a', git.MainHead.Length)} > \"$refs/{git.MainHead}\""
            : $"git reset --hard {git.OriginalHead}";
        var hook = Path.Combine(hooks.FullName, "post-merge");
        File.WriteAllText(hook, "#!/bin/sh\n" + action + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var failed = Dispatch(git, expectFallback: commandFailure);
        Assert.Equal(DeveloperBranchIntegrationStatus.Failed, failed.Status);
        Assert.Contains("failed the clean/current invariant", failed.Message);
        if (!commandFailure)
            Assert.Equal(git.OriginalHead, Git(git.Worktree, "rev-parse", "HEAD").Trim());
        var check = InfrastructureTestSupport.RunGitProbe(
            git.Worktree, ["merge-base", "--is-ancestor", git.MainHead, "HEAD"]);
        if (commandFailure)
            Assert.True(check.ExitCode > 1, check.StandardError);
        else
            Assert.Equal(1, check.ExitCode);
    }

    private static DeveloperBranchIntegrationResult Dispatch(AdditiveConflictGitFixture git, bool expectFallback = false)
    {
        var goal = new Goal(git.GoalId, "Integrate main", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        using var measurement = InProcessGitFunnel.PreserveCensusLaunches();
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("dispatch");
        var result = ConductorDriver.IntegrateMainBeforeDispatch(git.Repository, goal, AgentRole.Developer, "main");
        Assert.Equal(expectFallback, window.Close().Subcommands.ContainsKey("merge-base"));
        return result;
    }

    [Theory]
    [InlineData("eligible")]
    [InlineData("replace")]
    [InlineData("shallow")]
    public void RecordConflictMatchesGitAndLaunchesOnlyOnDecline(string history)
    {
        using var fixture = new Fixture();
        var git = fixture.GitFixture;
        using var realGit = InProcessGitFunnel.Observe(realOnly: true);
        var common = Path.Combine(git.Repository, ".git");
        var expected = Git(git.Worktree, "merge-base", git.OriginalHead, git.MainHead).Trim();
        Assert.Null(InProcessCommitAncestry.MergeBase(common, git.OriginalHead, git.MainHead, out var actual));
        Assert.Equal(expected, actual);
        if (history == "replace")
        {
            // Replace an untracked blob so both sides of the Widget conflict stay intact.
            var unused = Git(git.Repository, "hash-object", "-w", ".git/HEAD").Trim();
            var blob = Git(git.Repository, "rev-parse", $"main:{WidgetPath}").Trim();
            Git(git.Repository, "replace", unused, blob);
        }
        else if (history == "shallow")
        {
            File.WriteAllText(Path.Combine(common, "shallow"), expected + "\n");
        }

        using (var census = GitLaunchWindowCensus.Install())
        using (var window = census.OpenWindow("record"))
        {
            var result = fixture.Coordinator.TryRecord(fixture.Goal);
            var commands = window.Close().Subcommands;
            Assert.True(result.Started, result.Detail);
            Assert.Equal(history != "eligible", commands.ContainsKey("merge-base"));
        }

        var instruction = RecordedInstruction(fixture);
        var shortId = Git(git.Worktree, "rev-parse", "--short", expected).Trim();
        Assert.Contains($"since merge base {shortId}:", instruction);
        Assert.Equal(ConductorConflictIntegration.RenderConflictRoundInstruction(
            git.Worktree, [WidgetPath], git.OriginalHead, git.MainHead, expected), instruction);
    }
}
