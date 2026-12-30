using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;

// Parallel-safe: each fixture owns its repository, worktree, journal and kernel.
public sealed class ConductorConflictIntegrationFlakeRetryTests
{
    [Fact]
    public void Dispatch_ApparatusRetryDuringAdmittedMerge_ReadmitsRoundWithRecordedScope()
    {
        using var fixture = new IntegrationScopeFixture();
        var approvalId = AdmitAndRetry(fixture, RetryCause.EnvironmentApparatusFailure);
        var calls = fixture.Base.InnerCalls;

        AssertReadmitted(fixture, approvalId);

        Assert.Equal(calls, fixture.Base.InnerCalls);
    }

    [Fact]
    public void Dispatch_ApparatusRetryAfterAbortedMerge_RestartsAdmissionMerge()
    {
        using var fixture = new IntegrationScopeFixture();
        var approvalId = AdmitAndRetry(fixture, RetryCause.EnvironmentApparatusFailure);
        var git = fixture.Base.GitFixture;
        Git(git.Worktree, "merge", "--abort");
        git.AssertRestored();

        AssertReadmitted(fixture, approvalId);

        Assert.Equal(git.MainHead, Git(git.Worktree, "rev-parse", "MERGE_HEAD").Trim());
    }

    [Fact]
    public void Dispatch_NewSourceFindingRetry_DoesNotRebindRound()
    {
        using var fixture = new IntegrationScopeFixture();
        AdmitAndRetry(fixture, RetryCause.NewSourceFinding);
        var before = ReadRound(fixture);
        Git(fixture.Base.GitFixture.Worktree, "merge", "--abort");

        var result = fixture.Base.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);

        Assert.Equal(DeveloperBranchIntegrationStatus.Conflict, result.Status);
        Assert.False(result.CanDispatch);
        Assert.Equal(ConductorConflictIntegrationAdmissionTests.GuardText(fixture.Goal), result.Message);
        var after = ReadRound(fixture);
        Assert.Equal(before.GetProperty("RoundId").GetString(), after.GetProperty("RoundId").GetString());
        Assert.Equal(before.GetProperty("RetryAt").GetDateTimeOffset(), after.GetProperty("RetryAt").GetDateTimeOffset());
        Assert.Equal(before.GetProperty("Admission").GetProperty("RetryAt").GetDateTimeOffset(),
            after.GetProperty("Admission").GetProperty("RetryAt").GetDateTimeOffset());
    }

    private static string AdmitAndRetry(IntegrationScopeFixture fixture, RetryCause cause)
    {
        var intent = fixture.Intent();
        fixture.Owner.ApplyScope(fixture.Goal, intent);
        var admitted = fixture.Base.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, admitted.Status);
        var retryAt = ReadRound(fixture).GetProperty("RetryAt").GetDateTimeOffset();

        // Make the incoming cause authoritative so pending drift feedback cannot mask it.
        var task = fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Base.Developer.Id,
            "Retry after admission", cause, authoritativeRetryFeedback: true);
        Assert.Equal(cause, task.PendingRetryCause);
        Assert.True(task.LatestRetryAt > retryAt);
        return intent.Id;
    }

    private static void AssertReadmitted(IntegrationScopeFixture fixture, string approvalId)
    {
        var roundId = fixture.RoundId;
        var result = fixture.Base.Coordinator.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);

        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, result.Status);
        Assert.True(result.CanDispatch);
        Assert.Equal(new[] { "src/Other.cs" }, result.ApprovedAdditionalPaths);
        var git = fixture.Base.GitFixture;
        var developer = fixture.Base.Developer;
        Assert.True(ConductorConflictIntegrationMarker.Admits(developer, git.Worktree));
        var round = ReadRound(fixture);
        Assert.True(round.GetProperty("Admitted").GetBoolean());
        Assert.Equal(developer.LatestRetryAt, round.GetProperty("RetryAt").GetDateTimeOffset());
        var admission = round.GetProperty("Admission");
        Assert.Equal(developer.LatestRetryAt, admission.GetProperty("RetryAt").GetDateTimeOffset());
        Assert.Equal(approvalId, Assert.Single(admission.GetProperty("ApprovalIds").EnumerateArray()).GetString());
        var entries = GoalOperationJournal.Read(git.Repository, fixture.Goal.Id).Entries;
        foreach (var entry in entries.Where(item => item.Operation == ConductorConflictIntegration.OperationName))
            Assert.Equal(roundId, JsonSerializer.Deserialize<JsonElement>(entry.Detail!).GetProperty("RoundId").GetString());
    }

    private static JsonElement ReadRound(IntegrationScopeFixture fixture) =>
        JsonSerializer.Deserialize<JsonElement>(fixture.Base.Entry.Detail!);
}
