using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

using static ConductorDriverSharedHelpers;

[Xunit.Collection("IsolatedProcessSpawningShardD")]
public sealed class ConductorDriverTestsTouchedAnchorUnchangedClaimRepair
{
    private const string ViolationCode = "ERR_REVIEW_FINDING_TOUCHED_ANCHOR_CLAIMED_UNCHANGED";
    private const string ContractRepairPrefix = "review-finding contract-repair:";
    private static readonly ReviewFinding OpenFinding = new("F-1", ReviewFindingState.Open,
        new ReviewFindingLocation("src/A.cs", "A.Run", "guard"), "Guard remains advisory.", FindingSeverity.Advisory);

    [Xunit.Fact]
    public void RepairBrief_NamesBothFindingStateOptions()
    {
        var (kernel, goal, reviewer) = RecordPriorFinding(AgentRole.Reviewer, OpenFinding);
        RecordTouchedAnchorClaim(kernel, goal, reviewer,
            output => output.Replace("verdict: pass", "verdict: needs-work", StringComparison.Ordinal));

        var violation = Assert.IsType<ReviewFindingContractViolation>(reviewer.LastVerification!.ReviewFindingContractViolation);
        var brief = AutoReviewRetryConvergenceBriefBuilder.BuildContractRepairBrief(goal, reviewer, violation, 1, 2, "review.log");

        Assert.DoesNotContain("re-submit the SAME conclusion", brief, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("do not change your verdict", brief, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Keep verdict and blockers unchanged", brief, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"stable_id {OpenFinding.StableId} as resolved, or keep it open with a new description of the defect at current lines that does not use the word unchanged", brief, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void RepairBrief_EmptyLedgerListsPriorViolationContext()
    {
        var (_, goal, reviewer) = RecordPriorFinding(AgentRole.Reviewer, OpenFinding with { State = ReviewFindingState.Resolved });
        var violation = new ReviewFindingContractViolation(ViolationCode, "The prior anchor was touched.",
            OpenFinding.StableId, OpenFinding.StableId, OpenFinding.Location, OpenFinding.Location);

        var brief = AutoReviewRetryConvergenceBriefBuilder.BuildContractRepairBrief(goal, reviewer, violation, 1, 2, "review.log");

        var ledger = brief.Split("## CANONICAL_OPEN_ACTIVE_RECHECK", StringSplitOptions.None)[1]
            .Split("## PREVIOUSLY_CLAIMED_RESOLUTIONS", StringSplitOptions.None)[0];
        Assert.Contains("open_count: 0", ledger, StringComparison.Ordinal);
        Assert.Contains($"- stable_id: {OpenFinding.StableId} | prior_violation_context | {OpenFinding.Location}", ledger, StringComparison.Ordinal);
        Assert.DoesNotContain("report every finding as newly opened", brief, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact]
    public void PassingReviewerClaim_ResolvesPriorFindingWithoutRepairAndSurvivesReplay()
    {
        var (kernel, goal, reviewer) = RecordPriorFinding(AgentRole.Reviewer, OpenFinding);
        RecordTouchedAnchorClaim(kernel, goal, reviewer);

        var resolved = OpenFinding with { State = ReviewFindingState.Resolved };
        Assert.Null(reviewer.LastVerification!.ReviewFindingContractViolation);
        Assert.Equal(resolved, Assert.Single(reviewer.LastVerification.MergedReviewFindings!));
        Assert.Equal(WorkTaskStatus.Completed, reviewer.Status);

        var driver = MakeDriver(
            getFacts: _ => GoalLifecycleFacts.None,
            retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
                kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind));
        driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);
        Assert.DoesNotContain(goal.Timeline, IsContractRepairRetry);

        var nextFinding = OpenFinding with { StableId = "F-2", Location = new ReviewFindingLocation("src/B.cs", "B.Run") };
        kernel.RetryTask(goal.Id, reviewer.Id, "recheck after salvage");
        RecordRound(kernel, goal, reviewer, "review-later", ReviewerPassWithFinding(nextFinding));

        Assert.Null(reviewer.LastVerification!.ReviewFindingContractViolation);
        Assert.Equal(new[] { resolved, nextFinding }, reviewer.LastVerification.MergedReviewFindings);
    }

    [Xunit.Fact]
    public void PassingReviewerClaim_ReplaysResolvedPriorFindingInNextBrief()
    {
        var (kernel, goal, reviewer) = RecordPriorFinding(AgentRole.Reviewer, OpenFinding);
        RecordTouchedAnchorClaim(kernel, goal, reviewer);
        kernel.RetryTask(goal.Id, reviewer.Id, "recheck after salvage");

        var replayed = kernel.GetReviewFindingState(goal.Id, out var inconsistencies);
        Assert.Empty(inconsistencies);
        Assert.Equal(OpenFinding with { State = ReviewFindingState.Resolved }, Assert.Single(replayed));

        var brief = kernel.BuildTaskBrief(goal.Id, reviewer.Id).Content;
        var openScope = brief.Split("OPEN_ACTIVE_RECHECK count=", StringSplitOptions.None)[1]
            .Split("RESOLVED_CARRIED count=", StringSplitOptions.None)[0];
        var resolvedScope = brief.Split("RESOLVED_CARRIED count=", StringSplitOptions.None)[1]
            .Split("ROUND_DIFF_TOUCHED_ANCHORS", StringSplitOptions.None)[0];
        Assert.DoesNotContain(OpenFinding.StableId, openScope, StringComparison.Ordinal);
        Assert.Contains($"- {OpenFinding.StableId} | severity=advisory | {OpenFinding.Location} |", resolvedScope, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void PassingTesterClaimWithoutVerdict_ResolvesPriorFinding()
    {
        var (kernel, goal, tester) = RecordPriorFinding(AgentRole.Tester, OpenFinding);
        RecordTouchedAnchorClaim(kernel, goal, tester, OmitVerdict);

        Assert.Null(tester.LastVerification!.ReviewFindingContractViolation);
        Assert.Equal(OpenFinding with { State = ReviewFindingState.Resolved },
            Assert.Single(tester.LastVerification.MergedReviewFindings!));
        Assert.Equal(WorkTaskStatus.Completed, tester.Status);
    }

    [Xunit.Fact]
    public void BlockedPassingClaim_RetriesReviewerWithoutAdvancingReviewRound() =>
        AssertClaimRequiresRepair(output =>
            output.Replace("blockers: none", "blockers: blocked by an unresolved verification issue", StringComparison.Ordinal));

    [Xunit.Fact]
    public void NonPassingClaim_RetriesReviewerWithoutAdvancingReviewRound() =>
        AssertClaimRequiresRepair(output =>
            output.Replace("verdict: pass", "verdict: needs-work", StringComparison.Ordinal));

    private static void AssertClaimRequiresRepair(Func<string, string> formatOutput)
    {
        var (kernel, goal, reviewer) = RecordPriorFinding(AgentRole.Reviewer, OpenFinding);
        kernel.RetryTask(goal.Id, reviewer.Id, "recheck current candidate");
        var roundBefore = ReviewRetryCapReceipt.Create(goal, 7).Round;
        SubmitTouchedAnchorClaim(kernel, goal, reviewer, formatOutput);
        var violation = Assert.IsType<ReviewFindingContractViolation>(
            reviewer.LastVerification!.ReviewFindingContractViolation);
        Assert.Equal(ViolationCode, violation.Code);
        Assert.Equal(OpenFinding.StableId, violation.PriorStableId);
        Assert.Equal(WorkTaskStatus.Failed, reviewer.Status);
        Assert.Null(reviewer.LastVerification.MergedReviewFindings);
        Assert.Equal(roundBefore, ReviewRetryCapReceipt.Create(goal, 7).Round);

        TaskId? retriedTaskId = null;
        RetryRoundKind? retryRoundKind = null;
        string? retryMessage = null;
        string? escalation = null;
        var driver = MakeDriver(
            getFacts: _ => GoalLifecycleFacts.None,
            retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
            {
                retriedTaskId = taskId;
                retryRoundKind = roundKind;
                retryMessage = message;
                return kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind);
            },
            writeEscalation: (_, _, message) => escalation = message);

        var result = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

        Assert.IsType<ConductorAdvanceOutcome.Executed>(result.Outcome);
        Assert.Equal(reviewer.Id, retriedTaskId);
        Assert.Equal(RetryRoundKind.Mechanical, retryRoundKind);
        Assert.Equal(RetryRoundKind.Mechanical, reviewer.PendingRetryRoundKind);
        Assert.Equal(WorkTaskStatus.Assigned, reviewer.Status);
        Assert.All(goal.Tasks.Where(task => task.RequiredRole is AgentRole.Developer or AgentRole.Tester),
            task => Assert.Equal(WorkTaskStatus.Completed, task.Status));
        Assert.Contains(ViolationCode, retryMessage, StringComparison.Ordinal);
        Assert.Null(escalation);
        Assert.Equal(reviewer.Id, Assert.Single(goal.Timeline.Where(IsContractRepairRetry)).TaskId);
        Assert.Equal(roundBefore, ReviewRetryCapReceipt.Create(goal, 7).Round);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Task) RecordPriorFinding(
        AgentRole role, ReviewFinding finding)
    {
        var (kernel, goal) = SoftwareGoal();
        PassVerification(kernel, goal, goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer));
        if (role == AgentRole.Reviewer)
        {
            PassVerification(kernel, goal, goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester));
        }

        var task = goal.Tasks.Single(task => task.RequiredRole == role);
        var output = ReviewerPassWithFinding(finding);
        RecordRound(kernel, goal, task, "record-prior-finding", role == AgentRole.Tester ? OmitVerdict(output) : output);
        Assert.Null(task.LastVerification!.ReviewFindingContractViolation);
        Assert.Equal(finding, Assert.Single(task.LastVerification.MergedReviewFindings!));
        return (kernel, goal, task);
    }

    private static void RecordTouchedAnchorClaim(
        AgentOrchestratorKernel kernel, Goal goal, TaskSpec task, Func<string, string>? formatOutput = null)
    {
        kernel.RetryTask(goal.Id, task.Id, "recheck current candidate");
        SubmitTouchedAnchorClaim(kernel, goal, task, formatOutput);
    }

    private static void SubmitTouchedAnchorClaim(
        AgentOrchestratorKernel kernel, Goal goal, TaskSpec task, Func<string, string>? formatOutput)
    {
        var submitted = OpenFinding with
        {
            Location = OpenFinding.Location with { Hunk = "guard-at-current-lines" },
            Description = "REVIEW DEFECT: unchanged since the earlier reviewed abc1234 candidate"
        };
        var output = ReviewerPassWithFinding(submitted);
        RecordRound(kernel, goal, task, "recheck-touched-anchor", formatOutput?.Invoke(output) ?? output, [OpenFinding.Location]);
    }

    private static void RecordRound(
        AgentOrchestratorKernel kernel, Goal goal, TaskSpec task, string command, string output,
        IReadOnlyList<ReviewFindingLocation>? touchedAnchors = null)
    {
        DispatchTask(kernel, goal, task, command, reviewFindingTouchedAnchors: touchedAnchors);
        kernel.RecordDispatchExecutionResult(goal.Id, task.Id, new TaskVerificationRecord(
            command, "C:\\tmp", 0, output, string.Empty, DateTimeOffset.UtcNow, WorkerResultPresent: true));
    }

    private static string OmitVerdict(string output) =>
        output.Replace("verdict: pass" + Environment.NewLine, string.Empty, StringComparison.Ordinal);

    private static bool IsContractRepairRetry(ProgressEvent evt) =>
        evt.Kind == ProgressKind.TaskRetried && evt.Message.StartsWith(ContractRepairPrefix, StringComparison.Ordinal);
}
