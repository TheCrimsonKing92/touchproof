using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

// Parallel-safe: each replay owns its kernel and evidence artifact directory.
public sealed class TestFileEvidenceRequestRouteTests
{
    private const string CandidateSha = "0123456789abcdef0123456789abcdef01234567";
    private const string Failure = "Fixture.AlphaTests.FailsOnCandidate";

    [Theory]
    [InlineData(FindingCategory.TestEvidence, true, false)]
    [InlineData(FindingCategory.TestEvidence, false, true)]
    [InlineData(FindingCategory.Unspecified, true, true)]
    [InlineData(FindingCategory.SpecCompliance, true, true)]
    [InlineData(FindingCategory.SpecDefect, true, true)]
    [InlineData(FindingCategory.Correctness, true, true)]
    [InlineData(FindingCategory.TestCoverage, true, true)]
    [InlineData(FindingCategory.CodeQuality, true, true)]
    [InlineData(FindingCategory.OperatorOwned, true, true)]
    [InlineData(FindingCategory.AcceptanceOwned, true, true)]
    public void Select_SkipsOnlyTypedTestEvidenceRequests(FindingCategory category, bool hasRequest, bool selected)
    {
        var (_, goal) = SoftwareGoal();
        var finding = TestFileEvidenceFinding() with { Category = category };
        if (!hasRequest)
            finding = finding with { EvidenceRequest = null };

        Assert.Equal(selected ? [finding] : Array.Empty<ReviewFinding>(), TesterTestFileFindingRoute.Select(goal, [finding]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NoChangeDeveloperRound_RunsTestFileEvidenceAtCandidate(bool passed)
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

        var finding = TestFileEvidenceFinding();
        DispatchTask(kernel, goal, tester, "test", baseCommit: CandidateSha);
        var output = string.Join(Environment.NewLine,
            "WORKER_RESULT:", "files: none", "commands: inspect candidate",
            "tests: deferred - AlphaTests, BetaTests", "commit: none", "blockers: none",
            $"findings: {JsonSerializer.Serialize(new[] { finding })}", "touched_anchors: []", "verdict: needs-work",
            "model_fit: fixture/model - adequate - test-file evidence", "skills: none",
            "confidence: high", "END_WORKER_RESULT");
        kernel.RecordDispatchExecutionResult(goal.Id, tester.Id, new TaskVerificationRecord(
            "test", @"C:\tmp", 0, output, "", DateTimeOffset.UtcNow, WorkerResultPresent: true));
        Assert.Equal(WorkTaskStatus.Failed, tester.Status);
        Assert.Equal(CandidateSha, tester.LastVerification!.ReviewedCommit);
        var recordedFinding = Assert.Single(tester.LastVerification.MergedReviewFindings!);
        Assert.Equal(finding.StableId, recordedFinding.StableId);
        Assert.NotNull(recordedFinding.EvidenceRequest);
        Assert.Empty(TesterTestFileFindingRoute.Select(goal, [recordedFinding]));

        var policy = ConductorAutonomyPolicy.Permissive;
        var roundBefore = ReviewRetryCapReceipt.Create(goal, policy.ReviewAutoRetryStopRound).Round;
        var runs = new List<string>();
        var retries = new List<(TaskId Task, string Message)>();
        var artifactRoot = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                artifactRoot, TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null);
            var driver = MakeDriver(
                getLandingFileScopes: _ => ["src/Changed.cs"],
                getPreReviewEvidenceContext: _ => NoPreReviewContext(CandidateSha),
                focusedEvidenceAttemptCoordinator: coordinator,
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
            var selections = request.Split(';', StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(["Infrastructure.Tests:AlphaTests", "Infrastructure.Tests:BetaTests"], selections);
            var attempt = coordinator.TryReadLatest(goal.Id.Value);
            Assert.NotNull(attempt);
            Assert.Equal(request, attempt.FocusedEvidenceRequest);
            Assert.Equal(CandidateSha, attempt.BranchHeadSha);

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
                Assert.StartsWith($"ACTIONABLE_CANDIDATE_RED candidate_sha={CandidateSha};", retry.Message, StringComparison.Ordinal);
                Assert.Contains($"finding_ids={finding.StableId};", retry.Message, StringComparison.Ordinal);
                Assert.Contains($"failing_tests={Failure}", retry.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(artifactRoot, recursive: true);
        }
    }

    private static ReviewFinding TestFileEvidenceFinding() => EvidenceFindingWithRequest(
        "Run both focused selections on the current candidate.", "test-file-evidence", classes: ["AlphaTests", "BetaTests"])
        with { Location = new("tests/App/WorkerTests.cs:42", "WorkerTests.Run") };
}
