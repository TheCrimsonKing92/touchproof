using Mcg.AgentOrchestrator.Core;

public sealed class ReviewerAdvisoryOperatorOwnedFindingTests
{
    private const string RejectionPrefix =
        "Reviewer WORKER_RESULT verdict rejected: merged structured finding state still has open blocking stable_id(s): ";

    [Xunit.Fact]
    public void AdvisoryOperatorOwnedFindingDoesNotRejectPass()
    {
        var (kernel, goal, reviewer) = RecordPass("advisory");

        var finding = Assert.Single(kernel.GetOpenAdvisoryReviewFindings(goal.Id));
        Assert.Equal("OP-1", finding.StableId);
        Assert.Equal(FindingSeverity.Advisory, finding.Severity);
        Assert.Equal(FindingCategory.OperatorOwned, finding.Category);
        Assert.NotEqual(WorkTaskStatus.Failed, reviewer.Status);
        Assert.DoesNotContain(goal.Timeline, evt => evt.TaskId == reviewer.Id &&
            evt.Message.StartsWith(RejectionPrefix, StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void UnboundBlockingOperatorOwnedFindingRejectsPassWithDiagnostic()
    {
        var (_, goal, reviewer) = RecordPass("blocking");

        Assert.Equal(WorkTaskStatus.Failed, reviewer.Status);
        var failure = Assert.Single(goal.Timeline, evt =>
            evt.TaskId == reviewer.Id && evt.Kind == ProgressKind.TaskFailed);
        Assert.Equal(RejectionPrefix + "OP-1; OP-1: severity=blocking category=operator-owned.", failure.Message);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Reviewer) RecordPass(string severity)
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var reviewer = new TaskSpec(TaskId.New(), "Review result", AgentRole.Reviewer);
        var goal = kernel.CreateGoal("Review operator procedure", [reviewer]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        kernel.RecordTaskDispatch(goal.Id, reviewer.Id, new TaskDispatchRecord(
            "codex-cli", "review", "C:\\repo", clock.UtcNow));
        kernel.RecordDispatchExecutionResult(goal.Id, reviewer.Id, new TaskVerificationRecord(
            "review", "C:\\repo", 0, StructuredReviewerResult(severity), string.Empty, clock.UtcNow,
            WorkerResultPresent: true, DispatchStartedAt: clock.UtcNow));
        return (kernel, goal, reviewer);
    }

    private static string StructuredReviewerResult(string severity) =>
        $$$"""
        WORKER_RESULT:
        files: none
        commands: review
        tests: pass - deterministic fixture
        commit: none
        blockers: none
        findings: [{"stable_id":"OP-1","state":"open","location":{"file":"src/A.cs","region":"A.Run"},"description":"Operator procedure requires review.","severity":"{{{severity}}}","category":"operator-owned"}]
        touched_anchors: []
        criteria_verdicts: []
        verdict: pass
        model_fit: fixture/model - adequate - deterministic review
        skills: none
        confidence: high
        END_WORKER_RESULT
        """;
}
