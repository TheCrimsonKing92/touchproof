using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

public sealed class AcceptanceOwnedFindingCarryTests
{
    private const string Candidate = "candidate-a";
    private const string StableId = "unrelated-cleanup-failure";
    private const string Request = """{"selections":[{"test_project":"tests/Other.Tests/Other.Tests.csproj","test_class":"OtherCleanupTests"}]}""";

    [Theory]
    [InlineData(AgentRole.Tester)]
    [InlineData(AgentRole.Reviewer)]
    public void PassingScopeCarriesFindingWithoutWorkerFailure(AgentRole role)
    {
        var (kernel, goal, task) = Record(role);

        Assert.Equal(WorkTaskStatus.Completed, task.Status);
        Assert.True(kernel.BuildVerificationGate(goal.Id).IsSatisfied);
        Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskNote && item.TaskId == task.Id &&
            item.Message == $"ACCEPTANCE_FINDING_CARRIED stable_id={StableId}; candidate_sha={Candidate}");
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        Assert.DoesNotContain(goal.Timeline, item => item.Kind is ProgressKind.TaskFailed or ProgressKind.TaskRetried);
        Assert.All(goal.CriterionEvidenceObligations, item => Assert.Equal(CriterionEvidenceOwner.Worker, item.Owner));
    }

    [Fact]
    public void GatePassClosesCarryWithReceiptAndSurvivesRecovery()
    {
        var (kernel, goal, _) = Record();
        kernel = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot());
        goal = kernel.GetGoal(goal.Id);
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));

        kernel.RecordCarriedAcceptanceFindingGateOutcome(goal.Id, Candidate, passed: true, source: "attempt:gate-1");
        var receipt = Assert.Single(goal.Timeline.Where(item =>
            item.Message.StartsWith("ACCEPTANCE_FINDING_CLOSED ", StringComparison.Ordinal)));
        Assert.Null(receipt.TaskId);
        Assert.Contains($"stable_id={StableId}; candidate_sha={Candidate}; receipt=full-acceptance:{Candidate}", receipt.Message);
        Assert.Contains("attempt:gate-1", receipt.Message);
        Assert.Empty(AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));

        kernel = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot());
        goal = kernel.GetGoal(goal.Id);
        kernel.RecordCarriedAcceptanceFindingGateOutcome(goal.Id, Candidate, passed: true, source: "attempt:gate-2");
        Assert.Single(goal.Timeline.Where(item => item.Message.StartsWith("ACCEPTANCE_FINDING_CLOSED ", StringComparison.Ordinal)));
        Assert.Empty(AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
    }

    [Fact]
    public void OtherCandidateCannotSettleCarry()
    {
        var (kernel, goal, _) = Record();
        kernel.RecordCarriedAcceptanceFindingGateOutcome(goal.Id, "candidate-b", passed: true, source: "attempt:other");
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        Assert.DoesNotContain(goal.Timeline, item => item.Message.StartsWith("ACCEPTANCE_FINDING_CLOSED ", StringComparison.Ordinal));
    }

    [Fact]
    public void GateFailureRetainsFindingAndReportsItsIdWithoutWorkerRetry()
    {
        var (kernel, goal, task) = Record();
        kernel.RecordAcceptanceFailure(goal.Id, ["OtherCleanupTests failed"], Candidate, "main-a");

        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        Assert.Contains(goal.Timeline, item => item.TaskId is null &&
            item.Message.Contains($"Acceptance gate failed for carried finding: stable_id={StableId}; candidate_sha={Candidate}", StringComparison.Ordinal));
        Assert.Equal(ReviewFindingState.Open, Assert.Single(task.LastVerification!.MergedReviewFindings!).State);
        Assert.Equal(WorkTaskStatus.Completed, task.Status);
        Assert.DoesNotContain(goal.Timeline, item => item.Kind is ProgressKind.TaskRetried or ProgressKind.TaskFailed);

        kernel = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot());
        goal = kernel.GetGoal(goal.Id);
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        kernel.RecordCarriedAcceptanceFindingGateOutcome(goal.Id, Candidate, passed: true, source: "attempt:retry-gate");
        Assert.Empty(AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
    }

    [Theory]
    [InlineData("correctness", Request)]
    [InlineData("acceptance-owned", null)]
    [InlineData("acceptance-owned", "{\"selections\":[]}")]
    [InlineData("acceptance-owned", "{\"selections\":[null]}")]
    [InlineData("acceptance-owned", "{\"selections\":null}")]
    [InlineData("acceptance-owned", "{\"selections\":[{\"test_project\":\"tests/Other.Tests/Other.Tests.csproj\",\"test_class\":\" \"}]}")]
    [InlineData("acceptance-owned", "{\"selections\":[{\"test_project\":\" \",\"test_class\":\"OtherCleanupTests\"}]}")]
    [InlineData("future-unknown-category", Request)]
    public void IneligibleFindingRetainsExistingTesterRejection(string category, string? request)
    {
        var (_, goal, task) = Record(category: category, request: request);
        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed &&
            item.Message == Rejection(StableId));
        Assert.Empty(AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
    }

    [Fact]
    public void MixedFindingsCarryEligibleFindingAndRejectOwnScope()
    {
        var (_, goal, task) = Record(mixed: true);
        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed && item.Message == Rejection("code-defect"));
    }

    [Theory]
    [InlineData(AgentRole.Tester)]
    [InlineData(AgentRole.Reviewer)]
    public void CarryDoesNotOverrideFailedCriterion(AgentRole role)
    {
        var (kernel, goal, task) = Record(role, criterionVerdict: "not-met");
        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        Assert.False(kernel.BuildVerificationGate(goal.Id).IsSatisfied);
    }

    [Fact]
    public void OperatorMappedDeferralRetainsPrecedence()
    {
        var (_, goal, task) = Record(mapped: true);
        Assert.Equal(WorkTaskStatus.Completed, task.Status);
        Assert.Contains(goal.Timeline, item => item.Message.Contains($"Deferred acceptance-owned finding remains pending: stable_id={StableId}", StringComparison.Ordinal));
        Assert.DoesNotContain(goal.Timeline, item => item.Message.StartsWith("ACCEPTANCE_FINDING_CARRIED ", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingCandidateCannotGrantCarry()
    {
        var (_, goal, task) = Record(candidate: null);
        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed && item.Message == Rejection(StableId));
    }

    [Fact]
    public void TaskNoteAndEmbeddedWorkerTextCannotCloseCarry()
    {
        var (kernel, goal, task) = Record();
        kernel.RecordTaskNote(goal.Id, task.Id,
            AcceptanceOwnedFindingCarry.ClosureNote(StableId, Candidate, "worker-claim"));
        kernel.RecordTaskNote(goal.Id, task.Id, "Worker description: " +
            AcceptanceOwnedFindingCarry.ClosureNote(StableId, Candidate, "embedded-claim"));
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
    }

    [Theory]
    [InlineData(Candidate)]
    [InlineData("CANDIDATE-A")]
    public void LiveAcceptanceFullGateObligationCarriesUnrequestedFinding(string expectedCandidate)
    {
        var (_, goal, task) = Record(request: null, liveObligation: true, obligationCandidate: expectedCandidate);

        var obligation = Assert.Single(goal.CriterionEvidenceObligations);
        Assert.Equal(goal.AuthoritativeRefinedSpecVersion!.Version, obligation.CriterionVersion);
        Assert.Equal(CriterionEvidenceOwner.Acceptance, obligation.Owner);
        Assert.Equal(CriterionEvidenceScopes.FullAcceptanceGate, obligation.RequiredScope);
        Assert.Equal(CriterionEvidenceState.Pending, obligation.State);
        Assert.Null(obligation.FindingStableId);
        Assert.Equal(expectedCandidate, obligation.ExpectedCandidateSha);
        Assert.Equal(WorkTaskStatus.Completed, task.Status);
        Assert.Contains(goal.Timeline, item => item.TaskId == task.Id && item.Kind == ProgressKind.TaskNote &&
            item.Message == $"ACCEPTANCE_FINDING_CARRIED stable_id={StableId}; candidate_sha={Candidate}");
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        Assert.DoesNotContain(goal.Timeline, item => item.Kind is ProgressKind.TaskFailed or ProgressKind.TaskRetried ||
            item.Message.StartsWith("Deferred acceptance-owned finding", StringComparison.Ordinal));
    }

    [Fact]
    public void ObligationCarrySurvivesRecoveryAndClosesOnlyByGoalGateReceipt()
    {
        var (kernel, goal, task) = Record(request: null, liveObligation: true);
        kernel = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot());
        goal = kernel.GetGoal(goal.Id);
        var obligation = Assert.Single(goal.CriterionEvidenceObligations);
        Assert.Equal(goal.AuthoritativeRefinedSpecVersion!.Version, obligation.CriterionVersion);
        Assert.Equal(CriterionEvidenceOwner.Acceptance, obligation.Owner);
        Assert.True(obligation.HasValidEvidenceState);
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));

        kernel.RecordCarriedAcceptanceFindingGateOutcome(goal.Id, "candidate-b", passed: true, source: "other");
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        kernel.RecordTaskNote(goal.Id, task.Id, AcceptanceOwnedFindingCarry.ClosureNote(StableId, Candidate, "worker"));
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        kernel.RecordCarriedAcceptanceFindingGateOutcome(goal.Id, Candidate, passed: true, source: "gate");
        Assert.Contains(goal.Timeline, item => item.TaskId is null &&
            item.Message == AcceptanceOwnedFindingCarry.ClosureNote(StableId, Candidate, "gate"));
        Assert.Empty(AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("worker")]
    [InlineData("operator")]
    [InlineData("other-candidate")]
    [InlineData("duplicate-criterion")]
    [InlineData("superseded-version")]
    [InlineData("other-finding")]
    [InlineData("multiple-matches")]
    public void UnqualifiedLiveObligationRetainsExistingTesterRejection(string variant)
    {
        var (_, goal, task) = Record(request: null, arrange: (kernel, target) =>
        {
            if (variant == "none")
            {
                Assert.Empty(target.CriterionEvidenceObligations);
                return;
            }

            var owner = variant == "operator" ? CriterionEvidenceOwner.Operator : CriterionEvidenceOwner.Acceptance;
            var obligation = kernel.MapCriterionEvidenceOwner(target.Id, 0, 1, owner, "operator",
                findingStableId: variant == "other-finding" ? "another-id" : null,
                expectedCandidateSha: variant == "other-candidate" ? "candidate-b" : Candidate);
            Assert.Equal(owner, obligation.Owner);
            Assert.Equal(variant == "other-candidate" ? "candidate-b" : Candidate, obligation.ExpectedCandidateSha);
            Assert.Equal(variant == "other-finding" ? "another-id" : null, obligation.FindingStableId);
            switch (variant)
            {
                case "worker":
                    // Restore treats a persisted Worker claim as malformed.
                    target.RestoreCriterionEvidenceObligations([obligation with { Owner = CriterionEvidenceOwner.Worker }]);
                    Assert.Equal(CriterionEvidenceOwner.Unknown, Assert.Single(target.CriterionEvidenceObligations).Owner);
                    break;
                case "duplicate-criterion":
                    target.RestoreCriterionEvidenceObligations([obligation, obligation]);
                    Assert.Equal(2, target.CriterionEvidenceObligations.Count(item =>
                        item.CriterionVersion == 1 && item.CriterionIndex == 0 && item.State != CriterionEvidenceState.Repaired));
                    break;
                case "superseded-version":
                    kernel.RecordGoalRefinement(target.Id, new RefinedSpec("Updated", ["Updated criterion"],
                        VerificationClass.TestVerifiable, [], []));
                    target.RestoreCriterionEvidenceObligations([obligation]);
                    Assert.Equal(2, target.AuthoritativeRefinedSpecVersion!.Version);
                    Assert.Equal(1, Assert.Single(target.CriterionEvidenceObligations).CriterionVersion);
                    break;
                case "multiple-matches":
                    kernel.MapCriterionEvidenceOwner(target.Id, 1, 1, owner, "operator", expectedCandidateSha: Candidate);
                    Assert.Equal(2, target.CriterionEvidenceObligations.Count);
                    break;
            }
        }, twoCriteria: variant == "multiple-matches");

        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed && item.Message == Rejection(StableId));
        Assert.Empty(AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        Assert.DoesNotContain(goal.Timeline, item => item.Message.StartsWith("ACCEPTANCE_FINDING_CARRIED ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("operator-owned")]
    [InlineData("unspecified")]
    [InlineData("correctness")]
    public void LiveObligationDoesNotCarryIneligibleCategory(string category)
    {
        var (_, goal, task) = Record(category: category, request: null, liveObligation: true);
        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed && item.Message == Rejection(StableId));
        Assert.Empty(AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
    }

    [Fact]
    public void LiveObligationCarryRejectsCorrectnessFindingInSameResult()
    {
        var (_, goal, task) = Record(request: null, mixed: true, liveObligation: true);
        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed && item.Message == Rejection("code-defect"));
    }

    [Fact]
    public void LiveObligationCarryDoesNotOverrideFailedCriterion()
    {
        var (_, baseline, _) = Record(criterionVerdict: "not-met");
        var (kernel, goal, task) = Record(request: null, criterionVerdict: "not-met", liveObligation: true);
        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        Assert.False(kernel.BuildVerificationGate(goal.Id).IsSatisfied);
        Assert.Equal([StableId], AcceptanceOwnedFindingCarry.GetOpenCarried(goal, Candidate));
        Assert.Equal(Assert.Single(baseline.Timeline, item => item.Kind == ProgressKind.TaskFailed).Message,
            Assert.Single(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed).Message);
    }

    [Fact]
    public void UnboundOperatorFindingCompletesTesterButKeepsLandingBlocked()
    {
        var (kernel, goal, task) = Record(category: "operator-owned", request: null, arrange: MapOperator);

        Assert.Equal(WorkTaskStatus.Completed, task.Status);
        Assert.DoesNotContain(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed && item.Message == Rejection(StableId));
        var obligation = Assert.Single(goal.GetLandingPrerequisiteObligations(Candidate));
        Assert.Equal(CriterionEvidenceOwner.Operator, obligation.Owner);
        Assert.Null(obligation.FindingStableId);
        Assert.Equal(Candidate, obligation.ExpectedCandidateSha);
        Assert.Equal(CriterionEvidenceState.Pending, obligation.State);
        Assert.Null(obligation.ReceiptId);
        Assert.False(obligation.HasSatisfiedEvidenceFor(Candidate));
        Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskNote && item.TaskId == task.Id &&
            item.Message == $"Deferred operator-owned finding remains pending: stable_id={StableId}; " +
                $"obligation={obligation.DisplayLabel}; owner=Operator; state=Pending; " +
                $"next_action={obligation.RequiredScope}; candidate_sha={Candidate}.");
        Assert.DoesNotContain(goal.Timeline, item => item.Message.Contains("state=Satisfied", StringComparison.Ordinal) ||
            item.Message.StartsWith("ACCEPTANCE_FINDING_", StringComparison.Ordinal));
        Assert.True(goal.Status is GoalStatus.Verifying or GoalStatus.Verified);
        var refusal = Assert.Throws<InvalidOperationException>(() => kernel.CompleteGoal(goal.Id, "Review passed."));
        Assert.Contains("criterion evidence obligations remain outstanding", refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("other-candidate")]
    [InlineData("superseded-version")]
    [InlineData("duplicate-criterion")]
    [InlineData("two-operators")]
    [InlineData("other-finding")]
    [InlineData("conflicting-binding")]
    [InlineData("wrong-label", "acceptance-owned")]
    [InlineData("wrong-label", "unspecified")]
    public void UnqualifiedOperatorDeferralRetainsTesterRejection(string variant, string category = "operator-owned")
    {
        var (_, goal, task) = Record(category: category, request: null,
            twoCriteria: variant is "two-operators" or "conflicting-binding", arrange: (kernel, target) =>
        {
            if (variant == "none")
            {
                Assert.Empty(target.CriterionEvidenceObligations);
                return;
            }

            var obligation = kernel.MapCriterionEvidenceOwner(target.Id, 0, 1, CriterionEvidenceOwner.Operator, "operator",
                findingStableId: variant == "other-finding" ? "another-id" : null,
                expectedCandidateSha: variant == "other-candidate" ? "candidate-b" : Candidate);
            Assert.Equal(CriterionEvidenceOwner.Operator, obligation.Owner);
            Assert.Equal(variant == "other-candidate" ? "candidate-b" : Candidate, obligation.ExpectedCandidateSha);
            Assert.Equal(variant == "other-finding" ? "another-id" : null, obligation.FindingStableId);
            switch (variant)
            {
                case "superseded-version":
                    kernel.RecordGoalRefinement(target.Id, new RefinedSpec("Updated", ["Updated criterion"],
                        VerificationClass.TestVerifiable, [], []));
                    target.RestoreCriterionEvidenceObligations([obligation]);
                    Assert.Equal(2, target.AuthoritativeRefinedSpecVersion!.Version);
                    Assert.Equal(1, Assert.Single(target.CriterionEvidenceObligations).CriterionVersion);
                    break;
                case "duplicate-criterion":
                    target.RestoreCriterionEvidenceObligations([obligation, obligation]);
                    Assert.Equal(2, target.CriterionEvidenceObligations.Count(item => item.CriterionIndex == 0));
                    break;
                case "two-operators":
                    kernel.MapCriterionEvidenceOwner(target.Id, 1, 1, CriterionEvidenceOwner.Operator, "operator",
                        expectedCandidateSha: Candidate);
                    Assert.Equal(2, target.CriterionEvidenceObligations.Count(item => item.Owner == CriterionEvidenceOwner.Operator));
                    break;
                case "conflicting-binding":
                    kernel.MapCriterionEvidenceOwner(target.Id, 1, 1, CriterionEvidenceOwner.Acceptance, "operator",
                        findingStableId: StableId, expectedCandidateSha: Candidate);
                    break;
            }
        });

        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed && item.Message == Rejection(StableId));
        Assert.DoesNotContain(goal.Timeline, item => item.Message.StartsWith("Deferred operator-owned", StringComparison.Ordinal));
    }

    [Fact]
    public void OperatorDeferralLeavesCorrectnessFindingBlocking()
    {
        var (_, goal, task) = Record(category: "operator-owned", request: null, mixed: true, arrange: MapOperator);

        Assert.Equal(WorkTaskStatus.Failed, task.Status);
        Assert.Contains(goal.Timeline, item => item.Kind == ProgressKind.TaskFailed && item.Message == Rejection("code-defect"));
    }

    private static void MapOperator(AgentOrchestratorKernel kernel, Goal goal) =>
        kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Operator, "operator",
            expectedCandidateSha: Candidate);

    private static string Rejection(string id) =>
        $"Tester WORKER_RESULT rejected: merged structured finding state still has open blocking stable_id(s): {id}; automatic ownership routing required.";

    private static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Task) Record(
        AgentRole role = AgentRole.Tester, string category = "acceptance-owned", string? request = Request,
        bool mixed = false, string criterionVerdict = "met", bool mapped = false, string? candidate = Candidate,
        bool liveObligation = false, string obligationCandidate = Candidate,
        Action<AgentOrchestratorKernel, Goal>? arrange = null, bool twoCriteria = false)
    {
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Inspect current candidate", role);
        var goal = kernel.CreateGoal("Carry unrelated acceptance evidence", [task]);
        string[] criteria = twoCriteria ? ["Source handles the failure path", "Second check"] : ["Source handles the failure path"];
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec("Verify source", criteria,
            VerificationClass.TestVerifiable, [], []));
        if (mapped)
            kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance, "operator",
                findingStableId: StableId, expectedCandidateSha: Candidate);
        if (liveObligation)
            kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance, "operator",
                expectedCandidateSha: obligationCandidate);
        arrange?.Invoke(kernel, goal);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("fixture", "review", "C:\\fixture",
            DateTimeOffset.UtcNow, BaseCommit: candidate));
        var finding = Finding(StableId, category, request);
        if (mixed) finding += "," + Finding("code-defect", "correctness", Request);
        var output = string.Join(Environment.NewLine,
            "WORKER_RESULT:", "files: none", "commands: inspect", "tests: fail - unrelated cleanup failed",
            "commit: none", "blockers: none", $"findings: [{finding}]", "touched_anchors: []",
            "criteria_verdicts: [{\"criterion_index\":0,\"verdict\":\"" + criterionVerdict + "\",\"evidence\":\"Source verified\"}]",
            "verdict: needs-work", "model_fit: fixture/model - adequate - deterministic control", "skills: none",
            "confidence: high", "END_WORKER_RESULT");
        kernel.RecordDispatchExecutionResult(goal.Id, task.Id, new TaskVerificationRecord("review", "C:\\fixture",
            0, output, string.Empty, DateTimeOffset.UtcNow, WorkerResultPresent: true));
        return (kernel, goal, task);
    }

    private static string Finding(string stableId, string category, string? request) =>
        "{\"stable_id\":" + JsonSerializer.Serialize(stableId) +
        ",\"state\":\"open\",\"location\":{\"file\":\"tests/OtherCleanupTests.cs\",\"region\":" + JsonSerializer.Serialize(stableId) +
        "},\"description\":\"Acceptance cleanup requires a full gate receipt.\",\"severity\":\"blocking\",\"category\":" +
        JsonSerializer.Serialize(category) + (request is null ? "" : ",\"evidence_request\":" + request) + "}";
}
