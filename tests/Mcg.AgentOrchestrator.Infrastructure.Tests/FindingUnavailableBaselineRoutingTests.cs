using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static ConductorDriverSharedHelpers;

// Parallel-safe: each case owns its kernel, attempt directory and evidence.
public sealed class FindingUnavailableBaselineRoutingTests
{
    private const string CandidateSha = "abc1234";
    private const string FindingId = "needs-baseline";
    private const string TestClass = "OutsideTests";
    private const string FailingTest = TestClass + ".FailingMethod";

    [Fact]
    public void ConfirmedRedRerunWithCandidateCommitBaseline_RoutesDeveloper()
    {
        var result = Run("candidate-commit", "red");
        Assert.Contains("baseline arm commit matches candidate commit", result.BaselineAbsence, StringComparison.Ordinal);
        AssertDeveloperRoute(result);
    }

    [Theory]
    [InlineData("absent", "baseline arm absent")]
    [InlineData("inconclusive", "baseline arm Inconclusive")]
    public void UnavailableBaselineArm_ChoosesOutcomeAndRoutesDeveloper(string baseline, string reason)
    {
        var result = Run(baseline, "red");
        Assert.Contains(reason, result.BaselineAbsence, StringComparison.Ordinal);
        AssertDeveloperRoute(result);
    }

    [Fact]
    public void ConfirmedRedRerun_SettlesItsRequestInADistinctRequestBatch()
    {
        var result = Run("absent", "red", withSibling: true);
        AssertDeveloperRoute(result);
    }

    [Theory]
    [InlineData("unusable")]
    [InlineData("unconfirmed")]
    public void UnusableOrUnconfirmedRerun_EscalatesWithoutDeveloper(string rerun)
    {
        var result = Run("absent", rerun);
        Assert.Empty(result.Retries);
        Assert.Contains("Baseline execution failure", result.Escalation, StringComparison.Ordinal);
        Assert.Contains($"candidate_receipt_id={result.CandidateReceiptId}; baseline_receipt_id=none.",
            result.Escalation, StringComparison.Ordinal);
        Assert.Equal(FindingEvidenceRequestReceiptDecision.CandidateRerunUnusable, result.Terminal.Decision);
    }

    [Fact]
    public void ContentBoundGreenRerun_KeepsDeliveryRetry()
    {
        var result = Run("absent", "green");
        Assert.Equal(result.ReviewerId, Assert.Single(result.Retries).TaskId);
        Assert.Null(result.Escalation);
        Assert.Equal(FindingEvidenceRequestReceiptDecision.CandidateRerunGreen, result.Terminal.Decision);
    }

    [Theory]
    [InlineData(null, "none")]
    [InlineData("base-2", "base-2")]
    public void Escalation_NamesCandidateAndBaselineReceiptsSeparately(string? baselineId, string expectedBaselineId)
    {
        const string request = "Infrastructure.Tests:OutsideTests";
        var finding = EvidenceFindingWithRequest("Check the failure", FindingId, classes: [TestClass]);
        var batch = new FindingEvidenceBatch(FindingId, request, finding.EvidenceRequest!, [finding], []);
        var escalation = ConductorDriver.BuildBaselineExecutionFailureEscalation(CandidateSha, batch, "cand-1", baselineId);
        Assert.Equal(FailedGoalFindingObservationKind.FindingOperatorEvidenceRequired, escalation.Kind);
        Assert.Contains($"candidate_receipt_id=cand-1; baseline_receipt_id={expectedBaselineId}.",
            escalation.Evidence, StringComparison.Ordinal);

        if (baselineId is not null)
        {
            var red = CandidateRedFindingEvidence(request, CandidateSha, FailingTest);
            var arms = red.Arms!.Select(ConductorDriver.CreateFindingEvidenceArmReceipt)
                .Select(arm => arm.Arm == FindingEvidenceArm.Baseline
                    ? arm with { Disposition = FindingEvidenceArmDisposition.Inconclusive, Passed = false }
                    : arm).ToArray();
            Assert.True(CandidateRedBaselineInheritance.TryBuildUnattributableRedEscalation(
                CandidateSha, arms, batch, "cand-1", out var inherited, baselineReceiptId: baselineId));
            Assert.Equal(escalation, inherited);
        }
    }

    private static void AssertDeveloperRoute(RoutingResult result)
    {
        var retry = Assert.Single(result.Retries);
        Assert.Equal(result.DeveloperId, retry.TaskId);
        Assert.StartsWith("ACTIONABLE_CANDIDATE_RED ", retry.Message, StringComparison.Ordinal);
        Assert.Contains($"failing_tests={FailingTest}", retry.Message, StringComparison.Ordinal);
        Assert.Equal(FindingEvidenceRequestReceiptDecision.CandidateRerunRed, result.Terminal.Decision);
        Assert.Contains($"Baseline unavailable; candidate_rerun_receipt_id={result.Terminal.ReceiptId}.",
            retry.Message, StringComparison.Ordinal);
        Assert.Null(result.Escalation);
    }

    private static RoutingResult Run(string baseline, string rerun, bool withSibling = false)
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var (kernel, goal) = SoftwareGoal();
            var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
            foreach (var task in goal.Tasks.Where(task => task.Id != reviewer.Id))
                PassVerification(kernel, goal, task, hasCommittedChanges: task.Id == developer.Id);
            const string siblingId = "sibling-request";
            const string siblingClass = "SiblingTests";
            var redFinding = EvidenceFindingWithRequest("Check the failure", FindingId, classes: [TestClass]);
            var sibling = EvidenceFindingWithRequest("Check the independent behavior", siblingId,
                project: "Core.Tests", classes: [siblingClass]);
            FailReviewerNeedsWork(kernel, goal, reviewer, "The candidate failure needs a baseline",
                findings: withSibling ? [redFinding, sibling] : [redFinding]);

            var runs = 0;
            var siblingRuns = 0;
            var retries = new List<(TaskId TaskId, string Message)>();
            string? escalation = null;
            var driver = MakeDriver(
                getPreReviewEvidenceContext: _ => NoPreReviewContext(CandidateSha),
                focusedEvidenceAttemptCoordinator: new(Path.Combine(root, "attempts"), TrunkBranchName.Default,
                    runInline: true, acquireStableSlotLease: (_, _) => null),
                executionDirectory: root,
                getLandingFileScopes: _ => [],
                runFocusedEvidence: (_, request) =>
                {
                    if (request.Contains(siblingClass, StringComparison.Ordinal))
                    {
                        Assert.DoesNotContain(TestClass, request, StringComparison.Ordinal);
                        siblingRuns++;
                        return GreenRerun(root, request, siblingClass);
                    }
                    runs++;
                    var red = CandidateRedFindingEvidence(request, CandidateSha, FailingTest);
                    var candidate = red.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Candidate);
                    var baselineArm = red.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Baseline);
                    return runs switch
                    {
                        1 => red with { Arms = [candidate] },
                        2 when baseline == "candidate-commit" => red with { Arms = [candidate, baselineArm with { Sha = CandidateSha }] },
                        2 when baseline == "inconclusive" => red with
                        {
                            Arms = [candidate, baselineArm with { Disposition = FindingEvidenceArmDisposition.Inconclusive, Passed = false }]
                        },
                        2 => red with { Arms = [candidate] },
                        3 when rerun == "unusable" => throw new InvalidOperationException("Candidate re-run failed to execute."),
                        3 when rerun == "unconfirmed" => red with
                        {
                            Arms = [candidate with
                            {
                                Checks = candidate.Checks.Select(check => check with { FailingTestIdentities = [] }).ToArray()
                            }]
                        },
                        3 when rerun == "green" => GreenRerun(root, request),
                        3 => red with { Arms = [candidate] },
                        _ => throw new InvalidOperationException("Unexpected focused execution.")
                    };
                },
                retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
                {
                    retries.Add((taskId, message));
                    return kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind);
                },
                recordFindingEvidenceOutcome: (goalId, taskId, stableId, outcome, receipt) =>
                    kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt),
                recordFindingEvidenceRequest: (goalId, taskId, message) =>
                    kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
                recordFindingEvidenceRequestDispositions: (goalId, taskId, dispositions) =>
                    kernel.RecordFindingEvidenceRequestDispositions(goalId, taskId, dispositions),
                writeEscalation: (_, _, message) => escalation = message);
            driver.FindingEvidenceRequestReceiptRecorder = (goalId, taskId, receipt, message) =>
                kernel.RecordFindingEvidenceRequest(goalId, taskId, receipt, message);

            var identity = FindingRoundBatchCoordinator.Identity(driver, goal, reviewer);
            if (withSibling)
            {
                driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);
                Assert.Equal(0, siblingRuns);
                Assert.Equal(3, runs);
                Assert.Empty(retries);
                Assert.DoesNotContain(goal.Timeline, evt => evt.Kind == ProgressKind.TaskRetried && evt.TaskId == developer.Id);
                var executed = Assert.Single(FindingRoundBatchAccounting.Read(goal, identity!), item => item.Kind == "executed");
                Assert.Equal(FindingId, Assert.Single(executed.FindingIds));
                var pending = FindingRoundBatchAccounting.Summarize(goal, reviewer, identity!, "after red re-run");
                Assert.Equal(2, pending.BatchSize);
                Assert.Equal(1, pending.NewlyExecuted);
                Assert.False(pending.IsSettled);
            }
            driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            Assert.Equal(3, runs);
            var absence = Assert.Single(goal.Timeline, evt =>
                evt.FindingEvidenceRequest?.Decision == FindingEvidenceRequestReceiptDecision.BaselineArmAbsent);
            var terminal = Assert.Single(goal.Timeline.Select(evt => evt.FindingEvidenceRequest)
                .OfType<FindingEvidenceRequestReceipt>(), receipt => receipt.Decision is
                    FindingEvidenceRequestReceiptDecision.CandidateRerunRed or
                    FindingEvidenceRequestReceiptDecision.CandidateRerunGreen or
                    FindingEvidenceRequestReceiptDecision.CandidateRerunUnusable);
            Assert.Equal(absence.FindingEvidenceRequest!.ReceiptId, terminal.OriginalReceiptId);
            if (withSibling)
            {
                Assert.Equal(1, siblingRuns);
                var executed = FindingRoundBatchAccounting.Read(goal, identity!).Where(item => item.Kind == "executed").ToArray();
                var redOutcome = Assert.Single(executed, item => item.ReceiptId == terminal.OriginalReceiptId);
                Assert.Equal(FindingId, Assert.Single(redOutcome.FindingIds));
                Assert.Single(executed, item => item.FindingIds.SequenceEqual([siblingId]));
                var settled = FindingRoundBatchAccounting.Summarize(goal, reviewer, identity!, "after red re-run");
                Assert.Equal(2, settled.NewlyExecuted);
                Assert.True(settled.IsSettled);
            }
            return new RoutingResult(developer.Id, reviewer.Id, retries, escalation, absence.Message,
                absence.FindingEvidenceRequest.ReceiptId!, terminal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static FocusedEvidenceRunResult GreenRerun(string root, string request, string testClass = TestClass)
    {
        var green = ConductorDriverTestsFindingEvidenceReuse.RetainedEvidenceWithExecutedClasses(root, request, CandidateSha, [testClass]);
        return green with
        {
            Arms = [green.Arms!.Single(arm => arm.Arm == FindingEvidenceArm.Candidate)],
            OutcomeReason = FindingEvidenceOutcomeReason.ValidEvidence
        };
    }

    private sealed record RoutingResult(
        TaskId DeveloperId, TaskId ReviewerId, IReadOnlyList<(TaskId TaskId, string Message)> Retries,
        string? Escalation, string BaselineAbsence, string CandidateReceiptId, FindingEvidenceRequestReceipt Terminal);
}
