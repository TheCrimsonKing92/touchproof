using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverTests;

// Parallel-safe: synthetic workers, goal-local state, and a unique directory for the TRX fixture.
public sealed class CandidateRedSourceRepairRouteTests
{
    private const string Candidate = "abc1234";
    private const string Baseline = "def5678";
    private const string TestClass = "CandidateRepairFixtureTests";
    private const string FailingTest = "Fixture.CandidateRepairFixtureTests.RejectsInvalidSource";

    [Fact]
    public void NegativeControlRound_PlainCandidateRedRoutesDeveloperAndSupersedesNegativeControl()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var developer = new TaskSpec(TaskId.New(), "Implement source", AgentRole.Developer);
            var tester = new TaskSpec(TaskId.New(), "Verify source", AgentRole.Tester);
            var goal = kernel.CreateGoal("Route an existing candidate RED for source repair", [developer, tester]);
            kernel.ActivateGoal(goal.Id, DefaultAgents());
            PassVerification(kernel, goal, developer, hasCommittedChanges: true);
            kernel.RecordDispatchResultCommit(goal.Id, developer.Id, Candidate);

            var plain = EvidenceFindingWithRequest("The candidate fails the source check", "source-red",
                FindingCategory.Correctness, classes: [TestClass]) with
            {
                Location = new ReviewFindingLocation("src/Fixture.cs", "Fixture.Run", "validation")
            };
            var control = plain with
            {
                StableId = "source-negative-control",
                Description = "Verify the source check against the reverted source",
                EvidenceRequest = plain.EvidenceRequest! with { NegativeControl = FindingEvidenceNegativeControl.RevertSrc }
            };
            DispatchTask(kernel, goal, tester, "test", workingDirectory: root, baseCommit: Candidate);
            var stdout = string.Join(Environment.NewLine, "WORKER_RESULT:", "files: none", "commands: inspect",
                "tests: deferred - focused evidence required", "commit: none", "blockers: none",
                $"findings: {JsonSerializer.Serialize(new[] { plain, control })}", "touched_anchors: []", "verdict: needs-work",
                "model_fit: fixture/model - adequate - source verification", "skills: none", "confidence: high", "END_WORKER_RESULT");
            kernel.RecordDispatchExecutionResult(goal.Id, tester.Id, new("test", root, 0, stdout, "",
                DateTimeOffset.UtcNow, StandardOutputPath: Path.Combine(root, "tester.log"), WorkerResultPresent: true));
            Assert.Equal(WorkTaskStatus.Completed, developer.Status);
            Assert.Equal(WorkTaskStatus.Failed, tester.Status);
            Assert.True(WorkerResultBlockers.TryFindReviewFindingRound(tester.LastVerification,
                out var round, out var diagnostic, AgentRole.Tester), diagnostic);
            Assert.Equal(new[] { plain.StableId, control.StableId }, round.Findings.Select(finding => finding.StableId));

            var runs = new List<string>();
            var driver = MakeDriver(
                getPreReviewEvidenceContext: _ => NoPreReviewContext(Candidate),
                resolveFindingEvidenceSiblingClasses: (_, _, _) => [],
                focusedEvidenceAttemptCoordinator: new ConductorParallelAcceptanceAttemptCoordinator(
                    root, TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null),
                runFocusedEvidence: (_, request) =>
                {
                    runs.Add(request);
                    return new FocusedEvidenceRunResult(request, false, false, "Unexpected focused evidence run", []);
                },
                recordFindingEvidenceRequest: (goalId, taskId, message) => kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
                recordFindingEvidenceRun: (goalId, taskId, message) => kernel.RecordFindingEvidenceRun(goalId, taskId, message),
                recordFindingEvidenceRequestDispositions: (goalId, taskId, dispositions) =>
                    kernel.RecordFindingEvidenceRequestDispositions(goalId, taskId, dispositions),
                recordFindingEvidenceOutcome: (goalId, taskId, stableId, outcome, receipt) =>
                    kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt),
                executionDirectory: root);
            var identity = Assert.IsType<FindingEvidenceBatchIdentity>(FindingRoundBatchCoordinator.Identity(driver, goal, tester));
            var settings = driver._getFindingEvidenceEngineSettings(goal);
            var groups = round.Findings.Select(finding =>
            {
                Assert.True(ConductorDriver.TryNormalizeFindingEvidenceRequest(finding.EvidenceRequest!, settings, (_, _) => [],
                    out var request, out var executorRequest, out _, out var refusal), refusal);
                return new FindingEvidenceRequestGroup(ConductorDriver.BuildFindingEvidenceIdentity(request), executorRequest,
                    request, [finding]);
            }).ToArray();
            Assert.NotEqual(groups[0].Identity, groups[1].Identity);

            var plainRequest = groups[0];
            var receiptId = ConductorDriver.CreateFindingEvidenceReceiptId(Candidate, identity.RoundFingerprint,
                plainRequest.Identity, identity.ExecutionBasisIdentity);
            var trx = Path.Combine(root, "candidate.trx");
            ConductorDriverTestsActionableRedFailureDetail.WriteFailureTrx(trx, FailingTest);
            var receipt = new FindingEvidenceReceipt(receiptId, Candidate, plainRequest.TypedRequest, true, false,
                "Candidate RED with a green baseline",
                Arms:
                [
                    new(FindingEvidenceArm.Candidate, Candidate, FindingEvidenceArmDisposition.Red, true, false,
                        "Candidate failed", FailingTestIdentities: [FailingTest], ExecutedTestCount: 1, TestResultPaths: [trx]),
                    new(FindingEvidenceArm.Baseline, Baseline, FindingEvidenceArmDisposition.Green, true, true,
                        "Baseline passed", ExecutedTestCount: 1)
                ],
                RequestDispositions:
                [
                    new(plain.StableId, plainRequest.Identity, "executed", Decision: FindingEvidenceRequestDecision.Executed,
                        CandidateSha: Candidate, FindingRoundFingerprint: identity.RoundFingerprint,
                        SourceReceiptIds: [receiptId], ExecutionBasisIdentity: identity.ExecutionBasisIdentity)
                ],
                FindingRoundFingerprint: identity.RoundFingerprint, ExecutionBasisIdentity: identity.ExecutionBasisIdentity);
            kernel.RecordFindingEvidenceOutcome(goal.Id, tester.Id, plain.StableId,
                new(true, receiptId, ResultReason: FindingEvidenceOutcomeReason.CandidateRed,
                    RequestedSelectionIdentity: plainRequest.Identity), receipt);
            kernel.RecordFindingEvidenceRun(goal.Id, tester.Id,
                $"finding_id={plain.StableId}; receipt_id={receiptId}; execution_basis={identity.ExecutionBasisIdentity};");

            var plan = FindingRoundBatchSchedule.PlanRequests(goal, tester, groups, Candidate,
                identity.RoundFingerprint, identity.ExecutionBasisIdentity, usesKeyedRepository: false);
            var handled = driver.TryBuildFindingEvidenceRequest(goal, tester, ConductorAutonomyPolicy.Permissive, out var observation);

            Assert.True(handled && observation.Kind == FailedGoalFindingObservationKind.FindingActionableRed,
                $"Expected Developer repair. Observed {observation.Kind}: {observation.Evidence}. " +
                $"Stored receipt {receiptId}; red-covered requests: {string.Join(", ", plan.RedCovered.Select(item => item.Batch.Identity))}; " +
                $"executable requests: {string.Join(", ", plan.Executable.Select(batch => batch.Identity))}; " +
                $"started runs: {string.Join(", ", runs)}.");
            Assert.Equal(developer.Id, observation.TargetTaskId);
            Assert.Contains($"receipt_id={receiptId};", observation.Evidence, StringComparison.Ordinal);
            Assert.Contains($"failing_tests={FailingTest}", observation.Evidence, StringComparison.Ordinal);
            Assert.Contains($"[FAIL] {FailingTest} (Failed)", observation.Evidence, StringComparison.Ordinal);
            Assert.Contains("fatal: synthetic too big", observation.Evidence, StringComparison.Ordinal);
            Assert.Empty(runs);
            Assert.Single(goal.Timeline.Where(item => item.Kind == ProgressKind.FindingEvidenceRunRecorded));
            var superseded = Assert.Single(FindingRoundBatchAccounting.Read(goal, identity).Where(item => item.Kind == "superseded"));
            Assert.Equal(groups[1].Identity, superseded.Identity);
            Assert.Equal(control.StableId, Assert.Single(superseded.FindingIds));
            Assert.Equal(receiptId, superseded.ReceiptId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
