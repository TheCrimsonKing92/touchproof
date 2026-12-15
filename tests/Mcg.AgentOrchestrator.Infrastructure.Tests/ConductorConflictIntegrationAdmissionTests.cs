using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;
using static ConductorConflictIntegrationRecordTests;

// Parallel-safe: all git state and kernel state belong to each fixture.
public sealed class ConductorConflictIntegrationAdmissionTests
{
    [Fact]
    public void Dispatch_MatchingRound_StartsDiff3MergeAndAdmitsIdempotently()
    {
        using var fixture = new Fixture();
        fixture.Admit();
        var git = fixture.GitFixture;
        Assert.Equal(git.MainHead, Git(git.Worktree, "rev-parse", "MERGE_HEAD").Trim());
        Assert.Equal(git.OriginalHead, Git(git.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal(WidgetPath, Git(git.Worktree, "diff", "--name-only", "--diff-filter=U").Trim());
        Assert.Contains("<<<<<<< ", git.Read());
        Assert.Contains("||||||| ", git.Read());
        Assert.Contains("=======", git.Read());
        Assert.Contains(">>>>>>> ", git.Read());
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
        var calls = fixture.InnerCalls;
        // Recovery after a crash between merge and marker must also be idempotent.
        ConductorConflictIntegrationMarker.Remove(git.Worktree);
        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, result.Status);
        Assert.True(result.CanDispatch);
        Assert.Equal(git.OriginalHead, result.OriginalCandidateSha);
        Assert.Equal(git.MainHead, result.IntegratedMainSha);
        Assert.Equal(calls, fixture.InnerCalls);
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
    }

    [Fact]
    public void Dispatch_AssignedDeveloper_RecordsAndAdmitsQueuedRound()
    {
        using var fixture = new Fixture();
        var git = fixture.GitFixture;
        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, "finding feedback",
            RetryCause.NewSourceFinding, authoritativeRetryFeedback: true);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Developer.Status);
        var retryAt = fixture.Developer.LatestRetryAt;
        var retryCause = fixture.Developer.PendingRetryCause;
        var retryFeedback = fixture.Developer.AcceptedRetryFeedback;
        Assert.NotNull(retryAt);

        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);

        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, result.Status);
        Assert.True(result.CanDispatch);
        Assert.Equal(1, fixture.InnerCalls);
        Assert.Equal(GoalOperationStatus.Begin, fixture.Entry.Status);
        using var journal = JsonDocument.Parse(fixture.Entry.Detail!);
        var round = journal.RootElement;
        Assert.Equal(fixture.Developer.Id.Value, round.GetProperty("DeveloperTaskId").GetString());
        Assert.Equal(git.OriginalHead, round.GetProperty("OriginalHead").GetString());
        Assert.Equal(git.MainHead, round.GetProperty("MainSha").GetString());
        Assert.True(round.GetProperty("Admitted").GetBoolean());
        Assert.Equal(retryAt, round.GetProperty("RetryAt").Deserialize<DateTimeOffset?>());
        Assert.Equal(new[] { WidgetPath }, fixture.InnerResult!.ConflictPaths);
        Assert.Equal(fixture.InnerResult.ConflictPaths, round.GetProperty("ConflictPaths").Deserialize<string[]>());
        Assert.Equal(new[] { WidgetPath }, result.ConflictPaths);
        Assert.Empty(result.ApprovedAdditionalPaths);
        Assert.Equal(git.MainHead, Git(git.Worktree, "rev-parse", "MERGE_HEAD").Trim());
        Assert.Equal(git.OriginalHead, Git(git.Worktree, "rev-parse", "HEAD").Trim());
        Assert.Equal(WidgetPath, Git(git.Worktree, "diff", "--name-only", "--diff-filter=U").Trim());
        Assert.Contains("||||||| ", git.Read());
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));

        ConductorConflictIntegrationMarker.Remove(git.Worktree);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted,
            fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal).Status);
        Assert.Equal(1, fixture.InnerCalls);
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Developer, git.Worktree));
        Assert.Equal(0, fixture.RetryCalls);
        Assert.Equal(retryAt, fixture.Developer.LatestRetryAt);
        Assert.Equal(retryCause, fixture.Developer.PendingRetryCause);
        Assert.Same(retryFeedback, fixture.Developer.AcceptedRetryFeedback);

        using var timeline = JsonDocument.Parse(WorkerProfileDispatcher.SerializeSemanticTimeline(
            fixture.Goal.Timeline, git.Worktree, Path.Combine(git.Worktree, ".orchestrator-context")));
        var note = Assert.Single(timeline.RootElement.EnumerateArray(), evt =>
            evt.GetProperty("TaskId").GetString() == fixture.Developer.Id.Value &&
            evt.GetProperty("Kind").GetString() == nameof(ProgressKind.TaskNote));
        Assert.EndsWith(ClosingProcedure, note.GetProperty("Message").GetString());
        var brief = fixture.Kernel.BuildTaskBrief(fixture.Goal.Id, fixture.Developer.Id).Content;
        Assert.Contains("finding feedback", brief);
        Assert.Contains(ClosingProcedure, brief);
    }

    [Fact]
    public void Dispatch_WithoutRetryTimestamp_LeavesWorktreeReadyForOperator()
    {
        using var fixture = new Fixture(verifyDeveloper: false);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Developer.Status);
        Assert.Null(fixture.Developer.LatestRetryAt);

        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);

        Assert.Same(fixture.InnerResult, result);
        Assert.Equal(GuardText(fixture.Goal), result.Message);
        Assert.Empty(GoalOperationJournal.Read(fixture.GitFixture.Repository, fixture.Goal.Id).Entries);
        fixture.GitFixture.AssertRestored();
    }

    [Fact]
    public void Dispatch_QueuedRound_AllowsDispatchAndRejectsOutsideResolutionPath()
    {
        using var fixture = new Fixture();
        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, "finding feedback",
            RetryCause.NewSourceFinding, authoritativeRetryFeedback: true);

        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);

        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, result.Status);
        Assert.True(result.CanDispatch);
        Assert.DoesNotContain("dispatch blocked", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.Kernel.HumanInputRequests);

        fixture.Resolve(outside: true);
        var failure = fixture.Coordinator.Validate(fixture.Goal);
        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", failure);
        Assert.Equal(0, fixture.BuildCalls);
        fixture.GitFixture.AssertRestored();
    }

    [Theory]
    [InlineData("no record")]
    [InlineData("wrong head")]
    [InlineData("wrong cause")]
    [InlineData("wrong paths")]
    [InlineData("failed")]
    [InlineData("wrong retry time")]
    [InlineData("moved main")]
    public void Dispatch_NonMatchingRound_ReturnsOriginalGuardResult(string kind)
    {
        using var fixture = new Fixture();
        if (kind != "no record") Assert.True(fixture.Coordinator.TryRecord(fixture.Goal).Started);
        if (kind is "wrong head" or "wrong paths" or "failed" or "wrong retry time")
        {
            fixture.RewriteRound(root => new
            {
                OriginalHead = kind == "wrong head" ? new string('a', 40) : fixture.GitFixture.OriginalHead,
                MainSha = fixture.GitFixture.MainHead,
                ConflictPaths = kind == "wrong paths" ? new[] { WidgetPath, "src/Other.cs" } : new[] { WidgetPath },
                DeveloperTaskId = fixture.Developer.Id.Value,
                LandingGoalPrefixes = new[] { "aaaaaaaa" },
                RetryAt = kind == "wrong retry time" ? fixture.Developer.LatestRetryAt!.Value.AddTicks(1) : root.GetProperty("RetryAt").GetDateTimeOffset(),
                Admitted = false
            }, failed: kind == "failed");
        }
        if (kind == "wrong cause") fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Developer.Id, "new source",
            RetryCause.NewSourceFinding, authoritativeRetryFeedback: true);
        if (kind == "moved main")
        {
            File.WriteAllText(Path.Combine(fixture.GitFixture.Repository, "src/Other.cs"), "new main\n");
            Commit(fixture.GitFixture.Repository, "Main moved");
        }
        var result = fixture.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        Assert.Same(fixture.InnerResult, result);
        Assert.Equal(DeveloperBranchIntegrationStatus.Conflict, result.Status);
        Assert.False(result.CanDispatch);
        Assert.Equal(GuardText(fixture.Goal), result.Message);
        fixture.GitFixture.AssertRestored();
    }

    internal static string GuardText(Goal goal) => $"Developer dispatch blocked: main conflicts with {GoalWorktrees.BranchName(goal.Id)} in src/Widget.cs. Conflict resolution requires semantic ownership and must be performed by the conductor or operator; do not instruct a worker to rebase or resolve the branch integration.";
}
