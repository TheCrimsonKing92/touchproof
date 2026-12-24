using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

public sealed class EvidenceRequestFindingOwnerRouteTests
{
    private const string CandidateSha = "0123456789abcdef0123456789abcdef01234567";
    private const string SourceFile = "src/Worker.cs";
    private const string Failure = "Fixture.AlphaTests.FailsOnCandidate";

    [Fact]
    public void SourceTestEvidenceWithRequestHasNoDeveloperTrigger()
    {
        var (_, goal) = SoftwareGoal();
        var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
        var finding = SourceEvidenceFinding();

        Assert.Null(TesterFindingOwnerRoute.BuildTrigger(goal, tester, [finding], executionDirectory: null));
        Assert.False(TesterFindingOwnerRoute.NeedsOwnerRoute([finding]));
    }

    [Theory]
    [InlineData(FindingCategory.Correctness, true)]
    [InlineData(FindingCategory.TestCoverage, true)]
    [InlineData(FindingCategory.SpecCompliance, true)]
    [InlineData(FindingCategory.CodeQuality, true)]
    [InlineData(FindingCategory.TestEvidence, false)]
    public void OtherSourceFindingsKeepDeveloperTrigger(FindingCategory category, bool hasRequest)
    {
        var (_, goal) = SoftwareGoal();
        var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
        var finding = SourceEvidenceFinding() with { Category = category };
        if (!hasRequest) finding = finding with { EvidenceRequest = null };

        var trigger = TesterFindingOwnerRoute.BuildTrigger(goal, tester, [finding], executionDirectory: null);

        Assert.NotNull(trigger);
        Assert.Equal(finding, Assert.Single(trigger.DeveloperOwnedFindings!));
        Assert.Equal(category == FindingCategory.TestEvidence, TesterFindingOwnerRoute.NeedsOwnerRoute([finding]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NoChangeDeveloperRoundRecoversTesterEvidenceAtCandidate(bool passed)
    {
        var (kernel, goal) = SoftwareGoal();
        var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
        PassVerification(kernel, goal, developer, hasCommittedChanges: true);
        kernel.RecordDispatchResultCommit(goal.Id, developer.Id, CandidateSha);
        kernel.RetryTask(goal.Id, developer.Id, "Replay Developer round on the same candidate.");
        DispatchTask(kernel, goal, developer, "develop", baseCommit: CandidateSha);
        kernel.RecordDispatchResultCommit(goal.Id, developer.Id, CandidateSha);
        kernel.RecordTaskVerification(goal.Id, developer.Id, new TaskVerificationRecord(
            "develop", @"C:\tmp", 0, "No change needed.", "", DateTimeOffset.UtcNow, HasCommittedChanges: false));

        var finding = SourceEvidenceFinding();
        DispatchTask(kernel, goal, tester, "test", baseCommit: CandidateSha);
        var output = string.Join(Environment.NewLine,
            "WORKER_RESULT:", "files: none", "commands: inspect candidate",
            "tests: deferred - AlphaTests, BetaTests", "commit: none", "blockers: none",
            $"findings: {JsonSerializer.Serialize(new[] { finding })}", "touched_anchors: []", "verdict: needs-work",
            "model_fit: fixture/model - adequate - source evidence", "skills: none",
            "confidence: high", "END_WORKER_RESULT");
        kernel.RecordDispatchExecutionResult(goal.Id, tester.Id, new TaskVerificationRecord(
            "test", @"C:\tmp", 0, output, "", DateTimeOffset.UtcNow, WorkerResultPresent: true));
        Assert.Equal(WorkTaskStatus.Failed, tester.Status);
        Assert.Equal(CandidateSha, tester.LastVerification!.ReviewedCommit);
        Assert.Same(developer, TesterFindingDeveloperTargetPolicy.Select(goal, tester));

        var policy = ConductorAutonomyPolicy.Permissive;
        var roundBefore = ReviewRetryCapReceipt.Create(goal, policy.ReviewAutoRetryStopRound).Round;
        var runs = new List<string>();
        var retries = new List<(TaskId Task, string Message)>();
        var artifactRoot = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var driver = MakeDriver(
                getPreReviewEvidenceContext: _ => NoPreReviewContext(CandidateSha),
                focusedEvidenceAttemptCoordinator: new ConductorParallelAcceptanceAttemptCoordinator(
                    artifactRoot, TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null),
                runFocusedEvidence: (_, request) =>
                {
                    runs.Add(request);
                    return passed
                        ? ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(
                            artifactRoot, request, CandidateSha)
                        : CandidateRedFindingEvidence(request, CandidateSha, Failure);
                },
                retryTaskWithCause: (goalId, taskId, message, roundKind, cause) =>
                {
                    retries.Add((taskId, message));
                    return kernel.RetryTaskAutomatically(goalId, taskId, message, cause, retryRoundKind: roundKind);
                },
                recordFindingEvidenceRequest: (goalId, taskId, message) =>
                    kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
                recordFindingEvidenceRun: (goalId, taskId, message) =>
                    kernel.RecordFindingEvidenceRun(goalId, taskId, message),
                recordFindingEvidenceRequestDispositions: (goalId, taskId, dispositions) =>
                    kernel.RecordFindingEvidenceRequestDispositions(goalId, taskId, dispositions),
                recordFindingEvidenceOutcome: (goalId, taskId, stableId, outcome, receipt) =>
                    kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt));
            driver.FindingEvidenceRequestReceiptRecorder = (goalId, taskId, receipt, message) =>
                kernel.RecordFindingEvidenceRequest(goalId, taskId, receipt, message);

            driver.BeginTick(kernel, tick: 1);
            driver.AdvanceOnce(goal, policy);

            var request = Assert.Single(runs);
            Assert.Contains("AlphaTests", request, StringComparison.Ordinal);
            Assert.Contains("BetaTests", request, StringComparison.Ordinal);
            Assert.DoesNotContain(goal.Timeline, item => item.TaskId == tester.Id &&
                item.FindingEvidenceRequest?.Decision == FindingEvidenceRequestReceiptDecision.PendingExecutionGate);

            if (passed)
            {
                Assert.Empty(retries);
                Assert.Equal(roundBefore, ReviewRetryCapReceipt.Create(goal, policy.ReviewAutoRetryStopRound).Round);
                Assert.Equal(WorkTaskStatus.Completed, tester.Status);
                var closed = Assert.Single(tester.LastVerification!.MergedReviewFindings!);
                Assert.Equal(finding.StableId, closed.StableId);
                Assert.Equal(ReviewFindingState.Resolved, closed.State);
                Assert.Equal(FindingEvidenceOutcomeReason.ValidEvidence, closed.EvidenceOutcome?.ResultReason);
                var receipt = Assert.Single(tester.LastVerification.FindingEvidenceReceipts!);
                Assert.Equal(receipt.ReceiptId, closed.EvidenceOutcome?.ReceiptId);
                Assert.Equal(CandidateSha, receipt.CandidateSha);
            }
            else
            {
                var retry = Assert.Single(retries);
                Assert.Equal(developer.Id, retry.Task);
                Assert.StartsWith("ACTIONABLE_CANDIDATE_RED", retry.Message, StringComparison.Ordinal);
                Assert.Contains(CandidateSha, retry.Message, StringComparison.Ordinal);
                Assert.Contains(finding.StableId, retry.Message, StringComparison.Ordinal);
                Assert.Contains(Failure, retry.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(artifactRoot, recursive: true);
        }
    }

    private static ReviewFinding SourceEvidenceFinding() => EvidenceFindingWithRequest(
        "Run both focused selections on the current candidate.", "source-evidence", classes: ["AlphaTests", "BetaTests"])
        with { Location = new(SourceFile, "Worker.Run") };
}
