using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;
using static ConductorDriverTestsTesterFindingRetry;

public sealed class TesterFindingEvidenceWithoutDeveloperTargetTests
{
    private static readonly string CandidateA = new('a', 40);
    private static readonly string CandidateB = new('b', 40);
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private const string FindingId = "T-FINDING";
    private const string WorkingDirectory = "C:\\tmp";

    [Xunit.Fact]
    public void GreenAtCurrentCandidateReturnsTheReceiptToTester()
    {
        var (kernel, goal, _, tester) = ReplayAdjudicatedDeveloperClose();
        var harness = new RetryHarness(kernel);
        var driver = harness.Driver(candidateShaOverride: CandidateB);

        var result = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(1, harness.FocusedRuns);
        var receipt = CurrentReceipt(tester);
        Assert.True(receipt.Accepted && receipt.Passed);
        Assert.Equal(tester.Id, harness.RetriedTaskId);
        Assert.Equal(RetryCause.CriterionEvidenceOwnerMismatch, harness.RetriedCause);
        Assert.Contains("route=tester", harness.RetryMessage, StringComparison.Ordinal);
        Assert.Contains(receipt.ReceiptId, harness.RetryMessage, StringComparison.Ordinal);
        Assert.IsType<ConductorAdvanceOutcome.Executed>(result.Outcome);
        Assert.Null(harness.Escalation);
        Assert.NotEqual(GoalStatus.Failed, goal.Status);
    }

    [Xunit.Fact]
    public void RedAtCurrentCandidateRoutesTheActionableReceipt()
    {
        var (kernel, goal, developer, tester) = ReplayAdjudicatedDeveloperClose();
        var harness = new RetryHarness(kernel);
        var driver = harness.Driver(candidateRed: true, candidateShaOverride: CandidateB);

        var result = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(1, harness.FocusedRuns);
        var receipt = CurrentReceipt(tester);
        Assert.True(receipt.Accepted);
        Assert.False(receipt.Passed);
        Assert.Equal(developer.Id, harness.RetriedTaskId);
        Assert.Equal(RetryCause.NewSourceFinding, harness.RetriedCause);
        Assert.Contains("ACTIONABLE_CANDIDATE_RED", harness.RetryMessage, StringComparison.Ordinal);
        Assert.Contains($"receipt_id={receipt.ReceiptId}", harness.RetryMessage, StringComparison.Ordinal);
        Assert.IsType<ConductorAdvanceOutcome.Executed>(result.Outcome);
        Assert.Null(harness.Escalation);
    }

    [Xunit.Fact]
    public void ReceiptAtCurrentCandidatePreventsDuplicateEvidence()
    {
        var (kernel, goal, _, tester) = ReplayAdjudicatedDeveloperClose();
        RecordRedReceipt(kernel, goal, tester, CandidateB, "red-at-b");
        var harness = new RetryHarness(kernel);
        var driver = harness.Driver(candidateShaOverride: CandidateB);

        var result = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

        Assert.Equal(0, harness.FocusedRuns);
        Assert.Equal("red-at-b", CurrentReceipt(tester).ReceiptId);
        Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Contains("could not be routed to an upstream Developer task", harness.Escalation, StringComparison.Ordinal);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Developer, TaskSpec Tester)
        ReplayAdjudicatedDeveloperClose()
    {
        var clock = new ReplayClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(kernel, DefaultAgents(), "Finding evidence after adjudication");
        var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);

        kernel.RecordTaskDispatch(goal.Id, developer.Id, new TaskDispatchRecord(
            "test-worker", "develop", WorkingDirectory, Start, BaseCommit: new string('0', 40)));
        kernel.RecordDispatchResultCommit(goal.Id, developer.Id, CandidateA);
        kernel.RecordTaskVerification(goal.Id, developer.Id, new TaskVerificationRecord(
            "develop", WorkingDirectory, 0, "ok", "", Start.AddMinutes(1), HasCommittedChanges: true));
        RecordFinding(kernel, goal, tester, CandidateA, Start.AddMinutes(2));
        RecordRedReceipt(kernel, goal, tester, CandidateA, "red-at-a");

        clock.UtcNow = Start.AddMinutes(4);
        kernel.RetryTask(goal.Id, developer.Id, "Repair the finding.", RetryCause.NewSourceFinding);
        kernel.RecordTaskDispatch(goal.Id, developer.Id, new TaskDispatchRecord(
            "test-worker", "develop", WorkingDirectory, Start.AddMinutes(5), BaseCommit: CandidateA));
        kernel.RecordDispatchExecutionResult(goal.Id, developer.Id, new TaskVerificationRecord(
            "develop", WorkingDirectory, 1, "", "Repair needs adjudication.", Start.AddMinutes(6)));
        const string closeNote = "Operator adjudicated the Developer closed.";
        clock.UtcNow = Start.AddMinutes(7);
        kernel.ReportTaskProgress(goal.Id, developer.Id, WorkTaskStatus.Completed, closeNote);
        kernel.RecordTaskVerification(goal.Id, developer.Id, ManualVerificationRecorder.Create(
            true, closeNote, WorkingDirectory, clock.UtcNow));
        // The worktree advances to B without a verified Developer dispatch that owns B.
        RecordFinding(kernel, goal, tester, CandidateB, Start.AddMinutes(8));
        clock.UtcNow = Start.AddMinutes(10);

        Assert.Equal(WorkTaskStatus.Completed, developer.Status);
        Assert.Equal(WorkTaskStatus.Failed, tester.Status);
        Assert.Equal(CandidateB, tester.LastVerification!.ReviewedCommit);
        Assert.Equal(ReviewFindingState.Open, Assert.Single(tester.LastVerification.MergedReviewFindings!).State);
        Assert.Null(TesterFindingDeveloperTargetPolicy.Select(goal, tester));
        var priorReceipt = Assert.Single(Receipts(tester));
        Assert.Equal(CandidateA, priorReceipt.CandidateSha);
        Assert.True(priorReceipt.Accepted);
        Assert.False(priorReceipt.Passed);
        return (kernel, goal, developer, tester);
    }

    private static void RecordFinding(
        AgentOrchestratorKernel kernel, Goal goal, TaskSpec tester, string candidate, DateTimeOffset dispatchedAt)
    {
        var location = new ReviewFindingLocation("src/Test.cs", "Test.Check");
        var finding = new ReviewFinding(
            FindingId,
            ReviewFindingState.Open,
            location,
            "The candidate requires a finding-specific response.",
            FindingSeverity.Blocking,
            FindingCategory.Correctness,
            new FindingEvidenceRequest([new FindingEvidenceSelection("Infrastructure.Tests", "ConductorDriverTests")]));
        var stdout = string.Join(Environment.NewLine,
            "WORKER_RESULT:", "files: none", "commands: inspect focused behavior",
            "tests: deferred - ConductorDriverTests", "commit: none", "blockers: none",
            $"findings: {JsonSerializer.Serialize(new[] { finding })}",
            "touched_anchors: []", "verdict: needs-work", "END_WORKER_RESULT");
        kernel.RecordTaskDispatch(goal.Id, tester.Id, new TaskDispatchRecord(
            "test-worker", "test", WorkingDirectory, dispatchedAt,
            BaseCommit: candidate, ReviewFindingTouchedAnchors: [location]));
        kernel.RecordDispatchExecutionResult(goal.Id, tester.Id, new TaskVerificationRecord(
            "test", WorkingDirectory, 0, stdout, "", dispatchedAt.AddMinutes(1),
            StandardOutputPath: WorkingDirectory + "\\tester.out.log",
            WorkerResultPresent: true, ReviewedCommit: candidate));
    }

    private static void RecordRedReceipt(
        AgentOrchestratorKernel kernel, Goal goal, TaskSpec tester, string candidate, string receiptId)
    {
        var finding = Assert.Single(tester.LastVerification!.MergedReviewFindings!);
        kernel.RecordFindingEvidenceOutcome(goal.Id, tester.Id, finding.StableId,
            new FindingEvidenceOutcome(
                Honoured: true, ReceiptId: receiptId, ResultReason: FindingEvidenceOutcomeReason.CandidateRed),
            new FindingEvidenceReceipt(
                receiptId, candidate, finding.EvidenceRequest!, Accepted: true, Passed: false,
                "Candidate assertions failed.",
                RequestDispositions:
                [
                    new FindingEvidenceRequestDisposition(
                        finding.StableId, "Infrastructure.Tests:ConductorDriverTests", "executed-standalone", "only-request")
                ]));
    }

    private static FindingEvidenceReceipt CurrentReceipt(TaskSpec tester) =>
        Assert.Single(Receipts(tester), receipt => receipt.CandidateSha == CandidateB);

    private static IEnumerable<FindingEvidenceReceipt> Receipts(TaskSpec tester) =>
        tester.VerificationHistory.SelectMany(verification => verification.FindingEvidenceReceipts ?? []);

    private sealed class ReplayClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = Start;
    }
}
