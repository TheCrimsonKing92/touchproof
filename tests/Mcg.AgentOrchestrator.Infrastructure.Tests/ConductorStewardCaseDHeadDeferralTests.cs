using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each harness has its own stores, clock, and head source.
public sealed class ConductorStewardCaseDHeadDeferralTests
{
    [Xunit.Theory]
    [Xunit.InlineData("no-developer")]
    [Xunit.InlineData("not-failed")]
    [Xunit.InlineData("no-retained-failure")]
    [Xunit.InlineData("no-retry")]
    [Xunit.InlineData("committed-change")]
    public void Detect_ineligible_state_skips_case_D_head_resolution(string state)
    {
        using var harness = new StewardCaseDHarness(state == "no-developer" ? AgentRole.Reviewer : AgentRole.Developer);
        if (state == "no-developer")
        {
            Assert.DoesNotContain(harness.Goal.Tasks, task => task.RequiredRole == AgentRole.Developer);
        }
        else
        {
            if (state == "no-retry")
                RecordFailureWithoutRetry(harness);
            else
                harness.Seed(resultCommit: state == "committed-change" ? StewardCaseDHarness.OtherSha : null);

            if (state == "not-failed")
                harness.Kernel.ReportTaskProgress(harness.Goal.Id, harness.Task.Id, WorkTaskStatus.Completed, "repair completed");
            if (state == "no-retained-failure")
                harness.Kernel.ClearAcceptanceFailure(harness.Goal.Id);

            Assert.Same(harness.Task, Assert.Single(harness.Goal.Tasks, task => task.RequiredRole == AgentRole.Developer));
            Assert.Equal(state == "not-failed" ? WorkTaskStatus.Completed : WorkTaskStatus.Failed, harness.Task.Status);
            Assert.Equal(state == "no-retained-failure" ? null : StewardCaseDHarness.Sha,
                harness.Goal.RetainedAcceptanceFailure?.BranchHeadSha);
            Assert.Equal(state == "no-retry", harness.Task.LatestRetryAt is null);
            Assert.False(harness.Task.LatestRetryInherited);
            var dispatch = Assert.IsType<TaskDispatchRecord>(harness.Task.LastDispatch);
            Assert.Equal(StewardCaseDHarness.Sha, dispatch.BaseCommit);
            Assert.Equal(state == "committed-change" ? StewardCaseDHarness.OtherSha : null, dispatch.ResultCommit);
            var verification = Assert.IsType<TaskVerificationRecord>(harness.Task.LastVerification);
            Assert.Equal(state == "committed-change", verification.HasCommittedChanges);
        }

        Assert.False(harness.Goal.IsTerminal);
        var headReads = 0;
        var detector = WithCountingHead(harness, () => headReads++);

        Assert.Empty(detector.Detect(harness.Goal));
        Assert.Equal(0, headReads);
    }

    [Xunit.Fact]
    public void Detect_eligible_state_resolves_head_once_and_emits_case_D_trigger()
    {
        using var harness = new StewardCaseDHarness();
        harness.Seed();
        var headReads = 0;
        var detector = WithCountingHead(harness, () => headReads++);

        var trigger = Assert.Single(detector.Detect(harness.Goal));

        Assert.Equal(1, headReads);
        Assert.Equal(ConductorStewardTriggerKind.DeveloperGateReopenNoCommit, trigger.Kind);
        Assert.Equal(harness.Goal.Id.Value, trigger.GoalId);
        Assert.Equal(harness.Task.Id.Value, trigger.TaskId);
        Assert.Equal(StewardCaseDHarness.Sha, trigger.CandidateSha);
        Assert.Equal(harness.Task.LastDispatch!.DispatchedAt, trigger.OccurredAt);
        Assert.Contains("Failed checks: failed-lane", trigger.Evidence, StringComparison.Ordinal);
        Assert.Contains($"Failing test: {StewardCaseDHarness.TestIdentity}: Assert.Equal expected 1 actual 2",
            trigger.Evidence, StringComparison.Ordinal);
        Assert.Contains(StewardCaseDHarness.GenuineReason, trigger.Evidence, StringComparison.Ordinal);
        Assert.Contains("Candidate changed paths: src/Changed.cs", trigger.Evidence, StringComparison.Ordinal);
        Assert.Equal(StewardCaseDHarness.WorkerResult, trigger.WorkerResult);
        Assert.Equal(
            [$"acceptance-failure-head={StewardCaseDHarness.Sha}", $"dispatch-base={StewardCaseDHarness.Sha}",
             $"apparatus-genuine={StewardCaseDHarness.Sha}", $"failing-test={StewardCaseDHarness.TestIdentity}"],
            trigger.EvidenceReferences);
        Assert.Equal(harness.Goal.RefinedSpec!.AcceptanceCriteria, trigger.AcceptanceCriteria);
    }

    private static ConductorStewardTriggerDetector WithCountingHead(StewardCaseDHarness harness, Action countRead) =>
        new(caseDSources: harness.Sources with
        {
            BranchHead = _ =>
            {
                countRead();
                return harness.Head;
            }
        });

    private static void RecordFailureWithoutRetry(StewardCaseDHarness harness)
    {
        var (kernel, goal, task, clock) = (harness.Kernel, harness.Goal, harness.Task, harness.Clock);
        kernel.RecordAcceptanceFailure(goal.Id, ["failed-lane"], StewardCaseDHarness.Sha);
        clock.Advance();
        kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("test-worker", "test.exe", harness.Root,
            clock.UtcNow, BaseCommit: StewardCaseDHarness.Sha));
        clock.Advance();
        kernel.RecordTaskVerification(goal.Id, task.Id, new TaskVerificationRecord("test.exe", harness.Root, 1,
            StewardCaseDHarness.WorkerResult, "DISPATCH_REJECTED reason=no-change-evidence", clock.UtcNow,
            WorkerResultPresent: true, OrchestratorFailureReason: "no-change-evidence"));
        kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "no repair found");
    }
}
