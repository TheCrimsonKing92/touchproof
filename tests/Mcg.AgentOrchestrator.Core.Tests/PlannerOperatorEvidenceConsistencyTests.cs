using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each case owns its in-memory goal, requests and providers.
public sealed class PlannerOperatorEvidenceConsistencyTests
{
    private const string CompletionMismatchNote = "planner-evidence-owner-mismatch-completion-";
    private const string SetAside = "Planner evidence request set aside:";
    private const string Candidate = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Criterion = "Supply the retained corpus provenance and empirical report.";
    private const string WorkerCriterion = "Preserve deterministic source validation.";
    private const string ReviewerCriterion = WorkerCriterion + " Reviewer owns; Reviewer executes. TEST-VERIFIABLE.";
    private const string Request = """
        PLANNER_EVIDENCE_REQUEST: {"criterion_index":1,"evidence_key":"corpus","availability":"post-implementation","owner":"operator","needed":"Supply retained corpus evidence","reason":"Operator observes the retained store"}
        """;
    private const string Result = "WORKER_RESULT:\nfiles: none\ncommands: inspect\ntests: deferred - PlannerOperatorEvidenceConsistencyTests\ncommit: none\nblockers: none\nmodel_fit: fixture/model - adequate\nskills: none\nconfidence: high\nEND_WORKER_RESULT";

    [Theory]
    [InlineData("post-implementation", "operator")]
    [InlineData("post-implementation", "OPERATOR")]
    [InlineData("post-landing", "operator")]
    public void RecorderSetsAsideOperatorRequestWhenCriterionDeclaresReviewer(string availability, string owner)
    {
        var f = new Fixture(criterion: ReviewerCriterion);
        var output = Request.Replace("\"post-implementation\"", $"\"{availability}\"", StringComparison.Ordinal)
            .Replace("\"operator\"", $"\"{owner}\"", StringComparison.Ordinal);
        var batch = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);
        Assert.False(batch.IsMalformed, batch.Diagnostic);

        var diagnostic = f.Kernel.RecordPlannerEvidenceBatch(f.Goal, f.Planner, batch, f.Goal.AuthoritativeBrief.Version, out _);

        Assert.Null(diagnostic);
        Assert.Contains("criterion 1 key=corpus declares worker owner Reviewer", Assert.Single(f.SetAsideNotes()).Message);
        Assert.Empty(f.Kernel.HumanInputRequests);
        Assert.Null(f.Hold);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecorderAcceptsOperatorRequestWhenCriterionIsUnmarkedOrOperatorMapped(bool operatorMapped)
    {
        var f = new Fixture(criterion: operatorMapped ? ReviewerCriterion : Criterion);
        if (operatorMapped) f.Map();
        var batch = AgentOutputDirectives.ParseHumanInputRequest(Request, AgentRole.Planner);

        var diagnostic = f.Kernel.RecordPlannerEvidenceBatch(f.Goal, f.Planner, batch, f.Goal.AuthoritativeBrief.Version, out _);

        Assert.Null(diagnostic);
        var request = Assert.Single(f.Kernel.HumanInputRequests);
        Assert.Equal("operator", request.EvidenceOwner);
        Assert.Equal(Assert.Single(batch.Directives).PlannerEvidence, request.PlannerEvidence);
    }

    [Theory]
    [InlineData("operator")]
    [InlineData("Operator")]
    [InlineData("OPERATOR")]
    [InlineData("oPeRaToR")]
    public void AcceptedOwnerCaseVariants_WithoutAuthority_HoldUntilMapped(string owner)
    {
        var f = new Fixture();
        f.Plan(Request.Replace("\"owner\":\"operator\"", $"\"owner\":\"{owner}\"", StringComparison.Ordinal));
        Assert.Equal(WorkTaskStatus.Completed, f.Planner.Status);
        var request = Assert.Single(f.Kernel.HumanInputRequests);
        Assert.Equal(owner, request.PlannerEvidence!.Owner);
        var discrepancy = Assert.Single(f.Hold!.Discrepancies);
        Assert.Equal(PlannerOperatorEvidenceProblem.MissingOwnership, discrepancy.Problem);
        Assert.Equal(request.Id, discrepancy.RequestId);
        Assert.Throws<InvalidOperationException>(() => f.DispatchReview());
        Assert.Null(f.Reviewer.LastDispatch);
        f.Map();
        Assert.Null(f.Hold);
        f.Review();
        Assert.Equal(WorkTaskStatus.Completed, f.Reviewer.Status);
        Assert.Single(f.Goal.GetLandingPrerequisiteObligations(Candidate));
    }

    [Fact]
    public void MissingAuthorityConsolidatesRequestsBeforeDispatchAndReplayPreservesWork()
    {
        var f = new Fixture();
        f.Plan(Request + "\n" + Request.Replace("\"corpus\"", "\"report\"", StringComparison.Ordinal));
        var before = JsonSerializer.Serialize(f.Kernel.ExportSnapshot());
        var hold = Assert.IsType<PlannerOperatorEvidenceConsistencyHold>(f.Hold);
        Assert.Equal(2, hold.Discrepancies.Count);
        Assert.All(hold.Discrepancies, item =>
        {
            Assert.Equal(PlannerOperatorEvidenceProblem.MissingOwnership, item.Problem);
            Assert.Equal(1, item.Source.CriterionIndex);
            Assert.Equal(1, item.CriterionVersion);
            Assert.Equal(f.Goal.Id.Value, item.Source.GoalId);
            Assert.Equal(f.Planner.Id.Value, item.Source.RequestingTaskId);
            Assert.NotNull(item.RequestId);
        });
        Assert.Contains("criterion-evidence-map", hold.Render());
        Assert.Contains("Planner brief amendment", hold.Render());
        for (var replay = 0; replay < 3; replay++)
        {
            Assert.Equal(hold.Identity, f.Hold!.Identity);
            var error = Assert.Throws<InvalidOperationException>(() => f.DispatchReview());
            Assert.Contains("MissingOwnership", error.Message);
            Assert.Null(f.Reviewer.LastDispatch);
            Assert.Equal(WorkTaskStatus.Assigned, f.Reviewer.Status);
            Assert.False(f.Kernel.NormalizeGoalLifecycleState(f.Goal.Id, "repeat readiness"));
        }
        Assert.Equal(before, JsonSerializer.Serialize(f.Kernel.ExportSnapshot()));
        Assert.Empty(f.Goal.CriterionEvidenceObligations);
        Assert.Equal(0, f.Reviewer.CriterionRetryCount);
        Assert.Equal(WorkTaskStatus.Completed, f.Planner.Status);
        f.Kernel = AgentOrchestratorKernel.FromSnapshot(f.Kernel.ExportSnapshot());
        Assert.Equal(hold.Identity, f.Hold!.Identity);
    }

    [Fact]
    public void Render_NamesPreCandidateOwnerMismatchRoute()
    {
        var f = new Fixture();
        f.Plan(Request);
        var hold = Assert.IsType<PlannerOperatorEvidenceConsistencyHold>(f.Hold);

        var detail = hold.Render();

        Assert.Contains("Before a candidate exists, if the criterion's own owner sentence names another role, route the Planner", detail);
        Assert.Contains("adjudicate --goal <goal> <planner task number> route --cause CriterionEvidenceOwnerMismatch " +
            "--text-file <explanation> --evidence <ref>", detail);
        Assert.Contains("criterion-evidence-map decision requires a candidate sha and applies only after a candidate exists", detail);
        Assert.Contains("Planner brief amendment", detail);
    }

    [Theory]
    [InlineData("structured")]
    [InlineData("marker")]
    [InlineData("mapping")]
    public void AuthoritativeOperatorOwnershipAllowsDeferralButRequiresCandidateReceipt(string authority)
    {
        var f = new Fixture(authority);
        f.Plan();
        if (authority == "mapping")
        {
            Assert.NotNull(f.Hold);
            f.Map();
        }
        var obligation = Assert.Single(f.Goal.CriterionEvidenceObligations);
        Assert.Null(f.Hold);
        Assert.False(VerificationFindingEvidencePolicy.IsWorkerOwnedCriterionObligation(f.Goal, 0));
        f.Kernel.NormalizeGoalLifecycleState(f.Goal.Id, "preserve authoritative obligation");
        Assert.Equal(obligation, Assert.Single(f.Goal.CriterionEvidenceObligations));
        f.Review();
        Assert.Equal(WorkTaskStatus.Completed, f.Reviewer.Status);
        Assert.Equal(GoalStatus.Verified, f.Goal.Status);
        Assert.Single(f.Goal.GetLandingPrerequisiteObligations(Candidate));
        Assert.Throws<InvalidOperationException>(() => f.Kernel.CompleteGoal(f.Goal.Id, "review is not evidence"));
        // Answer text and the request's completion never satisfy the obligation.
        f.Kernel.SubmitHumanInput(Assert.Single(f.Kernel.HumanInputRequests).Id, "Observation will follow.");
        Assert.Single(f.Goal.GetLandingPrerequisiteObligations(Candidate));
        Assert.Null(f.Hold);
        f.Kernel.RecordCriterionEvidence(f.Goal.Id, obligation.Id, CriterionEvidenceOwner.Operator,
            Candidate, "operator-observation", obligation.RequiredScope, true, "Bound observation receipt");
        var satisfied = Assert.Single(f.Goal.CriterionEvidenceObligations);
        f.Kernel.NormalizeGoalLifecycleState(f.Goal.Id, "preserve satisfied receipt");
        Assert.Equal(satisfied, Assert.Single(f.Goal.CriterionEvidenceObligations));
        Assert.Empty(f.Goal.GetLandingPrerequisiteObligations(Candidate));
        Assert.Single(f.Goal.GetLandingPrerequisiteObligations(new string('b', 40)));
        f.Kernel.CompleteGoal(f.Goal.Id, "Bound operator evidence supplied.");
        Assert.Equal(GoalStatus.Completed, f.Goal.Status);
    }

    [Theory]
    [InlineData("acceptance")]
    [InlineData("ambiguous")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    public void ConflictingDeclarationsCannotExemptCriterion(string conflict)
    {
        var f = new Fixture(conflict == "acceptance" ? "acceptance" : "structured");
        f.Plan();
        if (conflict != "acceptance")
        {
            var snapshot = f.Kernel.ExportSnapshot();
            var saved = snapshot.Goals[0];
            var obligation = Assert.Single(saved.CriterionEvidenceObligations!);
            if (conflict == "ambiguous")
            {
                var spec = saved.RefinedSpecVersions!.Single();
                saved = saved with { RefinedSpecVersions = [spec with { Spec = spec.Spec with
                { AcceptanceGateOwnedAcceptanceCriteria = [Criterion] } }] };
            }
            else saved = saved with { CriterionEvidenceObligations = conflict == "duplicate"
                ? [obligation, obligation] : [obligation with { Owner = CriterionEvidenceOwner.Unknown }] };
            f.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = [saved] });
        }
        var problem = Assert.Single(f.Hold!.Discrepancies);
        Assert.Equal(PlannerOperatorEvidenceProblem.ConflictingOwnership, problem.Problem);
        Assert.Contains("provenance=", problem.Declaration);
        Assert.Throws<InvalidOperationException>(() => f.DispatchReview());
        if (conflict != "acceptance")
            Assert.True(VerificationFindingEvidencePolicy.IsWorkerOwnedCriterionObligation(f.Goal, 0));
        Assert.Null(f.Reviewer.LastVerification);
        Assert.Single(f.Goal.GetLandingPrerequisiteObligations(Candidate).Select(item => item.CriterionIndex).Distinct());
    }

    [Theory]
    [InlineData("Observe behavior. REAL-WORLD-DEPENDENT.")]
    [InlineData("Operator observes the result after readiness.")]
    public void RequestAndWeakProseNeverEstablishAuthority(string criterion)
    {
        var f = new Fixture(criterion: criterion);
        f.Plan();
        Assert.Equal(PlannerOperatorEvidenceProblem.MissingOwnership, Assert.Single(f.Hold!.Discrepancies).Problem);
        Assert.Empty(f.Goal.CriterionEvidenceObligations);
        Assert.True(VerificationFindingEvidencePolicy.IsWorkerOwnedCriterionObligation(f.Goal, 0));
    }

    [Theory]
    [InlineData("goal")]
    [InlineData("task")]
    [InlineData("brief")]
    [InlineData("index")]
    [InlineData("payload")]
    [InlineData("unbound")]
    public void ForeignOrUnboundRecordedRequestCannotMatchAcceptedRound(string corruption)
    {
        var f = new Fixture();
        f.Plan();
        var snapshot = f.Kernel.ExportSnapshot();
        var request = Assert.Single(snapshot.HumanInputRequests);
        var identity = request.PlannerIdentity!;
        identity = corruption switch
        {
            "goal" => identity with { GoalId = GoalId.New().Value },
            "task" => identity with { RequestingTaskId = f.Reviewer.Id.Value },
            "brief" => identity with { BriefVersion = 2 },
            "index" => identity with { CriterionIndex = 2 },
            _ => identity
        };
        request = request with { PlannerIdentity = corruption == "unbound" ? null : identity,
            PlannerEvidence = corruption == "payload" ? request.PlannerEvidence! with { Needed = "Different request" } : request.PlannerEvidence };
        f.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with { HumanInputRequests = [request] });
        Assert.Equal(PlannerOperatorEvidenceProblem.InvalidRequestProvenance, Assert.Single(f.Hold!.Discrepancies).Problem);
        Assert.Throws<InvalidOperationException>(() => f.DispatchReview());
        Assert.Empty(f.Goal.CriterionEvidenceObligations);
        Assert.True(VerificationFindingEvidencePolicy.IsWorkerOwnedCriterionObligation(f.Goal, 0));
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("retry")]
    [InlineData("malformed")]
    [InlineData("failed")]
    public void OnlyCurrentAcceptedPlannerRoundParticipates(string state)
    {
        var f = new Fixture();
        if (state is "malformed" or "failed") f.Plan(state == "malformed" ? "PLANNER_EVIDENCE_REQUEST: {bad}" : Request,
            state == "failed" ? 1 : 0);
        else
        {
            f.Plan();
            Assert.NotNull(f.Hold);
            if (state == "revision") f.Kernel.ReviseGoalBrief(f.Goal.Id, "Replace the current brief without reusing requests.");
            else f.Kernel.RetryTask(f.Goal.Id, f.Planner.Id, "Replace the accepted Planner round.");
        }
        Assert.Null(f.Hold);
        Assert.Empty(f.Goal.CriterionEvidenceObligations);
        Assert.True(VerificationFindingEvidencePolicy.IsWorkerOwnedCriterionObligation(f.Goal, 0));
    }

    [Fact]
    public void IndependentWorkerCriterionRemainsEnforcedAfterOwnershipResolution()
    {
        var f = new Fixture(twoCriteria: true);
        f.Plan();
        Assert.Single(f.Hold!.Discrepancies);
        f.Map();
        Assert.Null(f.Hold);
        f.Review(workerVerdict: "not-verifiable");
        Assert.Equal(WorkTaskStatus.Failed, f.Reviewer.Status);
        Assert.True(VerificationFindingEvidencePolicy.IsWorkerOwnedCriterionObligation(f.Goal, 1));
        Assert.False(VerificationFindingEvidencePolicy.IsWorkerOwnedCriterionObligation(f.Goal, 0));
        Assert.Contains(f.Goal.Timeline, item => item.Kind == ProgressKind.TaskFailed &&
            item.Message.Contains("criterion_index=1", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplicitOperatorMappingResolvesAnOwnershipConflictWithoutDuplicateObligations()
    {
        var f = new Fixture("acceptance");
        f.Plan();
        Assert.Equal(PlannerOperatorEvidenceProblem.ConflictingOwnership, Assert.Single(f.Hold!.Discrepancies).Problem);
        f.Map();
        Assert.Null(f.Hold);
        var obligation = Assert.Single(f.Goal.CriterionEvidenceObligations);
        Assert.Equal(CriterionEvidenceOwner.Operator, obligation.Owner);
        Assert.Null(obligation.PlannerSources);
        Assert.Null(obligation.ReceiptId);
        Assert.Single(f.Goal.GetLandingPrerequisiteObligations(Candidate));
    }

    [Fact]
    public void DuplicateClaim_AuditedRepairAndReload_AllowDeferralWithEvidencePending()
    {
        var f = new Fixture("structured");
        f.Plan();
        var snapshot = f.Kernel.ExportSnapshot();
        var saved = snapshot.Goals[0];
        var canonical = Assert.Single(saved.CriterionEvidenceObligations!);
        f.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        { Goals = [saved with { CriterionEvidenceObligations = [canonical, canonical] }] });
        var unresolved = Assert.Single(f.Goal.CriterionEvidenceObligations,
            item => item.Owner == CriterionEvidenceOwner.Unknown);
        Assert.Equal(PlannerOperatorEvidenceProblem.ConflictingOwnership,
            Assert.Single(f.Hold!.Discrepancies).Problem);
        Assert.True(VerificationFindingEvidencePolicy.IsWorkerOwnedCriterionObligation(f.Goal, 0));
        Assert.Throws<InvalidOperationException>(() => f.DispatchReview());
        var replacement = f.Kernel.RepairMalformedCriterionEvidenceObligation(f.Goal.Id, unresolved.Id,
            0, 1, CriterionEvidenceOwner.Operator, "operator", "Resolve duplicate claim",
            "retained corpus observation", expectedCandidateSha: Candidate);
        Assert.Equal(canonical.Id, replacement.Id);
        var audit = Assert.Single(f.Goal.CriterionEvidenceObligations,
            item => item.State == CriterionEvidenceState.Repaired);
        Assert.Equal(replacement.Id, audit.ReplacementObligationId);
        Assert.Null(f.Hold);
        f.Reload();
        Assert.Contains(audit, f.Goal.CriterionEvidenceObligations);
        Assert.Null(f.Hold);
        Assert.False(VerificationFindingEvidencePolicy.IsWorkerOwnedCriterionObligation(f.Goal, 0));
        f.Review();
        Assert.Equal(WorkTaskStatus.Completed, f.Reviewer.Status);
        Assert.Equal(GoalStatus.Verified, f.Goal.Status);
        Assert.Equal(0, f.Reviewer.CriterionRetryCount);
        Assert.Contains(audit, f.Goal.CriterionEvidenceObligations);
        var pending = Assert.Single(f.Goal.GetLandingPrerequisiteObligations(Candidate));
        Assert.Equal(canonical.Id, pending.Id);
        Assert.Equal(CriterionEvidenceOwner.Operator, pending.Owner);
        Assert.Equal(Candidate, pending.ExpectedCandidateSha);
        Assert.Null(pending.ReceiptId);
        Assert.Throws<InvalidOperationException>(() => f.Kernel.CompleteGoal(f.Goal.Id, "Receipt still required"));
    }

    [Fact]
    public async Task ApiReadinessRefusesBeforeProviderEffects()
    {
        var f = new Fixture();
        f.Plan();
        var provider = new Provider();
        var runner = new AgentTaskRunner(f.Kernel, f.Agents, new InMemoryModelProviderRegistry([provider]));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(f.Goal.Id, f.Reviewer.Id));
        Assert.Contains(PlannerOperatorEvidenceConsistencyHold.State, error.Message);
        Assert.Equal(0, provider.Calls);
        Assert.Null(f.Reviewer.LastExecution);
        Assert.Equal(WorkTaskStatus.Assigned, f.Reviewer.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedBatchRecordsFiveGateRequestsAndSetsAsideTwoReviewerRequests(bool useDispatch)
    {
        var criteria = Enumerable.Range(1, 5)
            .Select(i => $"Check behavior {i}. Developer owns; Acceptance executes. TEST-VERIFIABLE.")
            .Append(ReviewerCriterion)
            .Append("Check recovery. Reviewer owns; Reviewer executes. TEST-VERIFIABLE.").ToArray();
        var f = new Fixture(dispatchPlanner: useDispatch, criteria: criteria);
        var gates = Enumerable.Range(1, 5).Select(i => $$"""
            PLANNER_EVIDENCE_REQUEST: {"criterion_index":{{i}},"evidence_key":"gate-{{i}}","availability":"post-implementation","owner":"acceptance-gate","needed":"Run checks","reason":"Acceptance executes","tests":["PlannerOperatorEvidenceConsistencyTests"]}
            """);
        var requests = new[] { 6, 7 }.Select(i => Request
            .Replace("\"criterion_index\":1", $"\"criterion_index\":{i}", StringComparison.Ordinal)
            .Replace("\"corpus\"", $"\"review-{i}\"", StringComparison.Ordinal));

        await f.CompletePlanAsync(useDispatch, string.Join("\n", gates.Concat(requests)));

        AssertCompletedWithoutRetry(f);
        Assert.Equal(Enumerable.Range(1, 5), f.Goal.GateTestObligations
            .Select(item => item.PlannerEvidence!.CriterionIndex).Order());
        Assert.Collection(f.SetAsideNotes(),
            note => Assert.Contains("criterion 6 key=review-6 declares worker owner Reviewer", note.Message),
            note => Assert.Contains("criterion 7 key=review-7 declares worker owner Reviewer", note.Message));
        Assert.Empty(f.Kernel.HumanInputRequests);
        Assert.Null(f.Hold);
    }

    [Theory]
    [InlineData("marker")]
    [InlineData("unmarked")]
    [InlineData("mapped")]
    public void EligibleOperatorRequestRecordsWithoutSetAside(string authority)
    {
        var criterion = authority switch
        {
            "marker" => Criterion + " Operator owns observation.",
            "mapped" => ReviewerCriterion,
            _ => Criterion
        };
        var f = new Fixture(criteria: [criterion, ReviewerCriterion]);
        if (authority == "mapped") f.Map();
        var second = Request.Replace("\"criterion_index\":1", "\"criterion_index\":2", StringComparison.Ordinal)
            .Replace("\"corpus\"", "\"review\"", StringComparison.Ordinal);
        var batch = AgentOutputDirectives.ParseHumanInputRequest(Request + "\n" + second, AgentRole.Planner);

        var diagnostic = f.Kernel.RecordPlannerEvidenceBatch(f.Goal, f.Planner, batch, f.Goal.AuthoritativeBrief.Version, out _);

        Assert.Null(diagnostic);
        var request = Assert.Single(f.Kernel.HumanInputRequests);
        Assert.Equal("operator", request.EvidenceOwner);
        Assert.Equal(batch.Directives[0].PlannerEvidence, request.PlannerEvidence);
        Assert.Contains("criterion 2 key=review declares worker owner Reviewer", Assert.Single(f.SetAsideNotes()).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetAsideOnlyCompletesWithoutHold(bool useDispatch)
    {
        var f = new Fixture(criterion: ReviewerCriterion, dispatchPlanner: useDispatch);

        await f.CompletePlanAsync(useDispatch);

        AssertSetAsideCompletion(f);
        Assert.Empty(f.Kernel.GetPendingBlockingHumanInput(f.Goal.Id));
        Assert.Empty(f.Kernel.HumanInputRequests);
        Assert.Null(f.Hold);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SetAsideCompletionPersistsWithoutRetry(bool useDispatch, bool reload)
    {
        var f = new Fixture(criterion: ReviewerCriterion, dispatchPlanner: useDispatch);
        await f.CompletePlanAsync(useDispatch);
        if (reload) f.Reload();

        AssertSetAsideCompletion(f);
        Assert.Null(f.Hold);
        Assert.Empty(f.Kernel.HumanInputRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionRejection_ObsoleteBrief_RequeuesPlannerWithoutFailure(bool useDispatch)
    {
        var f = new Fixture(criterion: ReviewerCriterion, dispatchPlanner: useDispatch);
        const string revised = "Replace the brief before the Planner finishes.";
        await f.CompletePlanAsync(useDispatch, Request, () =>
        {
            Assert.Equal(GoalStatus.Active, f.Goal.Status);
            f.Kernel.ReviseGoalBrief(f.Goal.Id, revised);
            Assert.Equal(GoalStatus.Active, f.Goal.Status);
        });

        Assert.Equal(GoalStatus.Active, f.Goal.Status);
        Assert.Equal(WorkTaskStatus.Assigned, f.Planner.Status);
        Assert.Null(f.Planner.LastVerification);
        if (useDispatch) Assert.Single(f.Planner.VerificationHistory);
        Assert.Empty(f.PlannerEvents(ProgressKind.TaskFailed));
        Assert.Empty(f.PlannerEvents(ProgressKind.TaskRetried));
        Assert.Empty(f.CompletionMismatchNotes());
        Assert.Empty(f.Kernel.HumanInputRequests);
        Assert.Empty(f.Goal.GateTestObligations);
        Assert.Single(f.PlannerEvents(ProgressKind.TaskNote), note =>
            note.Message == "Planner must re-plan: dispatch brief v1 was superseded by current brief v2.");

        var next = f.Planner.LastDispatch?.DispatchedAt.AddTicks(1) ?? DateTimeOffset.UtcNow;
        f.Kernel.RecordTaskDispatch(f.Goal.Id, f.Planner.Id, new TaskDispatchRecord("fixture", "plan", @"C:\fixture", next));
        Assert.Equal(2, f.Planner.LastDispatch!.BriefVersion);
        Assert.Equal(revised, f.Planner.LastDispatch.BriefSnapshot);
        Assert.Equal(GoalStatus.Active, f.Goal.Status);
    }

    [Theory]
    [InlineData(false, "out-of-range")]
    [InlineData(true, "out-of-range")]
    [InlineData(false, "precedence")]
    [InlineData(true, "precedence")]
    public async Task CompletionRejection_OtherDiagnostic_FailsWithoutRetry(bool useDispatch, string scenario)
    {
        var f = new Fixture(criterion: ReviewerCriterion, dispatchPlanner: useDispatch);
        var futureIndex = Request.Replace("\"criterion_index\":1", "\"criterion_index\":2", StringComparison.Ordinal)
            .Replace("\"corpus\"", "\"second\"", StringComparison.Ordinal);
        var batch = scenario == "precedence" ? Request + "\n" + futureIndex : futureIndex;

        await f.CompletePlanAsync(useDispatch, batch);

        Assert.Equal(WorkTaskStatus.Failed, f.Planner.Status);
        Assert.Empty(f.PlannerEvents(ProgressKind.TaskRetried));
        Assert.Empty(f.CompletionMismatchNotes());
        Assert.Empty(f.Kernel.HumanInputRequests);
        var failure = Assert.Single(f.PlannerEvents(ProgressKind.TaskFailed));
        Assert.Contains("criterion 2 is outside the authoritative criteria", failure.Message);
        if (useDispatch) Assert.Equal(failure.Message, f.Planner.LastVerification!.OrchestratorFailureReason);

        Assert.Empty(f.SetAsideNotes());
        Assert.Empty(f.Goal.GateTestObligations);

        var eligible = new Fixture(criterion: ReviewerCriterion, dispatchPlanner: useDispatch);
        await eligible.CompletePlanAsync(useDispatch);
        AssertSetAsideCompletion(eligible);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionOperatorOwner_AcceptsRequestWithoutRetry(bool useDispatch)
    {
        var f = new Fixture(authority: "marker", criterion: WorkerCriterion, dispatchPlanner: useDispatch);

        await f.CompletePlanAsync(useDispatch);

        Assert.Equal(WorkTaskStatus.Completed, f.Planner.Status);
        var request = Assert.Single(f.Kernel.HumanInputRequests);
        Assert.Equal("operator", request.EvidenceOwner);
        Assert.Equal("corpus", request.PlannerIdentity!.EvidenceKey);
        Assert.Empty(f.PlannerEvents(ProgressKind.TaskFailed));
        Assert.Empty(f.PlannerEvents(ProgressKind.TaskRetried));
        Assert.Empty(f.CompletionMismatchNotes());

        var workerOwned = new Fixture(criterion: ReviewerCriterion, dispatchPlanner: useDispatch);
        await workerOwned.CompletePlanAsync(useDispatch);
        AssertSetAsideCompletion(workerOwned);
    }

    private static void AssertSetAsideCompletion(Fixture f)
    {
        AssertCompletedWithoutRetry(f);
        Assert.Contains("criterion 1 key=corpus declares worker owner Reviewer", Assert.Single(f.SetAsideNotes()).Message);
    }

    private static void AssertCompletedWithoutRetry(Fixture f)
    {
        Assert.Equal(WorkTaskStatus.Completed, f.Planner.Status);
        Assert.Empty(f.PlannerEvents(ProgressKind.TaskFailed));
        Assert.Empty(f.PlannerEvents(ProgressKind.TaskRetried));
        Assert.Empty(f.CompletionMismatchNotes());
        Assert.DoesNotContain(f.Planner.VerificationHistory,
            item => item.CompletionVerdictRule == "planner-output-contract-rejected");
    }

    [Fact]
    public async Task ApiPlannerAcceptanceProducesTheSameMissingOwnershipHold()
    {
        var f = new Fixture(dispatchPlanner: false);
        var provider = new Provider(Request + "\n" + Result);
        var runner = new AgentTaskRunner(f.Kernel, f.Agents, new InMemoryModelProviderRegistry([provider]));
        await runner.RunAsync(f.Goal.Id, f.Planner.Id, TestContext.Current.CancellationToken);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(WorkTaskStatus.Completed, f.Planner.Status);
        Assert.Equal(PlannerOperatorEvidenceProblem.MissingOwnership, Assert.Single(f.Hold!.Discrepancies).Problem);
        var hash = f.Planner.LastExecution!.PlannerEvidenceCriteriaVersionHash;
        Assert.Equal(EffectiveAcceptanceCriteriaVersion.ComputeForGoal(f.Goal), hash);
        f.Kernel = AgentOrchestratorKernel.FromSnapshot(f.Kernel.ExportSnapshot());
        Assert.Equal(hash, f.Planner.LastExecution!.PlannerEvidenceCriteriaVersionHash);
        Assert.Equal(PlannerOperatorEvidenceProblem.MissingOwnership, Assert.Single(f.Hold!.Discrepancies).Problem);
        Assert.Throws<InvalidOperationException>(() => f.DispatchReview());
        Assert.Empty(f.Goal.CriterionEvidenceObligations);
    }

    [Fact]
    public async Task ApiCriteriaIdentityCannotBeBorrowedAfterAnInPlaceRefinementChange()
    {
        var f = new Fixture(dispatchPlanner: false);
        var runner = new AgentTaskRunner(f.Kernel, f.Agents,
            new InMemoryModelProviderRegistry([new Provider(Request + "\n" + Result)]));
        await runner.RunAsync(f.Goal.Id, f.Planner.Id, TestContext.Current.CancellationToken);
        Assert.Equal(PlannerOperatorEvidenceProblem.MissingOwnership, Assert.Single(f.Hold!.Discrepancies).Problem);
        f.Kernel.SetGoalRefinedSpec(f.Goal.Id, new RefinedSpec(f.Goal.Objective,
            ["A different retained observation."], VerificationClass.TestVerifiable, [], []));
        f.Kernel = AgentOrchestratorKernel.FromSnapshot(f.Kernel.ExportSnapshot());
        Assert.Equal(PlannerOperatorEvidenceProblem.InvalidRequestProvenance, Assert.Single(f.Hold!.Discrepancies).Problem);
        Assert.Throws<InvalidOperationException>(() => f.DispatchReview());
        Assert.Empty(f.Goal.CriterionEvidenceObligations);
    }

    [Fact]
    public void SubscriptionCriteria_ChangedBeforeCompletion_CannotRebindAcceptedRequest()
    {
        var f = new Fixture();
        var version = f.Goal.AuthoritativeRefinedSpecVersion!;
        var dispatchedHash = EffectiveAcceptanceCriteriaVersion.ComputeForGoal(f.Goal);
        Assert.Equal(dispatchedHash, f.Planner.LastDispatch!.PlannerEvidenceCriteriaVersionHash);
        const string changed = "A different operator observation.";
        f.Kernel.SetGoalRefinedSpec(f.Goal.Id, new RefinedSpec(f.Goal.Objective,
            [changed], VerificationClass.TestVerifiable, [], []) { OperatorOwnedAcceptanceCriteria = [changed] });
        Assert.Equal(version.RecordedAt, f.Goal.AuthoritativeRefinedSpecVersion!.RecordedAt);
        var currentHash = EffectiveAcceptanceCriteriaVersion.ComputeForGoal(f.Goal);
        Assert.NotEqual(dispatchedHash, currentHash);
        f.Reload();
        f.Kernel.ReplacePreparedTaskDispatch(f.Goal.Id, f.Planner.Id,
            f.Planner.LastDispatch! with { PlannerEvidenceCriteriaVersionHash = currentHash });
        Assert.Equal(dispatchedHash, f.Planner.LastDispatch!.PlannerEvidenceCriteriaVersionHash);
        Assert.Equal(dispatchedHash, Assert.Single(f.Planner.DispatchHistory).PlannerEvidenceCriteriaVersionHash);
        f.Plan();
        Assert.Equal(WorkTaskStatus.Completed, f.Planner.Status);
        Assert.Equal(currentHash, f.Planner.LastVerification!.AcceptanceCriteriaVersionHash);
        Assert.Single(f.Kernel.HumanInputRequests);
        f.Reload();
        Assert.Equal(dispatchedHash, f.Planner.LastDispatch!.PlannerEvidenceCriteriaVersionHash);
        Assert.Equal(PlannerOperatorEvidenceProblem.InvalidRequestProvenance,
            Assert.Single(f.Hold!.Discrepancies).Problem);
        Assert.Throws<InvalidOperationException>(() => f.DispatchReview());
        Assert.Null(f.Reviewer.LastDispatch);
        Assert.Equal(0, f.Reviewer.CriterionRetryCount);
        Assert.Single(f.Goal.GetLandingPrerequisiteObligations(Candidate));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("foreign-criteria")]
    public void SubscriptionCriteria_MissingOrForeignIdentity_RequireReplanning(string? hash)
    {
        var f = new Fixture("structured");
        f.Plan();
        Assert.Null(f.Hold);
        var snapshot = f.Kernel.ExportSnapshot();
        var saved = snapshot.Goals[0];
        var tasks = saved.Tasks.Select(task => task.RequiredRole != AgentRole.Planner ? task : task with
        {
            LastDispatch = task.LastDispatch! with { PlannerEvidenceCriteriaVersionHash = hash },
            DispatchHistory = task.DispatchHistory!.Select(dispatch => dispatch with
                { PlannerEvidenceCriteriaVersionHash = hash }).ToArray()
        }).ToArray();
        f.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = [saved with { Tasks = tasks }] });
        Assert.Equal(PlannerOperatorEvidenceProblem.InvalidRequestProvenance,
            Assert.Single(f.Hold!.Discrepancies).Problem);
        Assert.Throws<InvalidOperationException>(() => f.DispatchReview());
        Assert.Single(f.Goal.GetLandingPrerequisiteObligations(Candidate));
    }

    [Fact]
    public void CriterionVersionOrTextChangeCannotReuseAcceptedRequest()
    {
        var f = new Fixture();
        f.Plan();
        Assert.NotNull(f.Hold);
        f.Kernel.RecordGoalRefinement(f.Goal.Id, new RefinedSpec(f.Goal.Objective,
            ["A different operator observation."], VerificationClass.TestVerifiable, [], [])
        { OperatorOwnedAcceptanceCriteria = ["A different operator observation."] });
        var discrepancy = Assert.Single(f.Hold!.Discrepancies);
        Assert.Equal(2, discrepancy.CriterionVersion);
        Assert.Equal(PlannerOperatorEvidenceProblem.InvalidRequestProvenance, discrepancy.Problem);
        Assert.Throws<InvalidOperationException>(() => f.DispatchReview());
        Assert.Equal(0, f.Reviewer.CriterionRetryCount);
    }

    [Fact]
    public void ExistingPostLandingLifecycleIsPreservedWithoutRequestDerivedRephasing()
    {
        var f = new Fixture("postlanding");
        f.Plan();
        var duty = Assert.Single(f.Goal.CriterionEvidenceObligations);
        Assert.Null(f.Hold);
        f.Kernel.NormalizeGoalLifecycleState(f.Goal.Id, "retain lifecycle semantics");
        Assert.Equal(duty, Assert.Single(f.Goal.CriterionEvidenceObligations));
        Assert.Equal(CriterionEvidencePhase.PostLanding, duty.Phase);
        Assert.NotNull(duty.ObservationScope);
        Assert.Null(duty.Publication);
        Assert.Null(duty.ReceiptId);
    }

    [Theory]
    [InlineData(GoalStatus.Completed)]
    [InlineData(GoalStatus.Cancelled)]
    [InlineData(GoalStatus.Superseded)]
    [InlineData(GoalStatus.Failed)]
    public void TerminalGoalReadinessNeverMutatesAuthority(GoalStatus status)
    {
        var f = new Fixture();
        f.Plan();
        var snapshot = f.Kernel.ExportSnapshot();
        f.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = [snapshot.Goals[0] with { Status = status }] });
        var before = JsonSerializer.Serialize(f.Kernel.ExportSnapshot());
        Assert.Null(f.Hold);
        Assert.Equal(before, JsonSerializer.Serialize(f.Kernel.ExportSnapshot()));
    }

    private sealed class Provider(string output = Result, Action? beforeResponse = null) : IModelProvider
    {
        public string ProviderName => "OpenAI";
        internal int Calls { get; private set; }
        public Task<ModelResponse> CompleteAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            beforeResponse?.Invoke();
            return Task.FromResult(new ModelResponse(output, new ModelUsage(1, 1), "stop"));
        }
    }

    private sealed class Fixture
    {
        internal AgentOrchestratorKernel Kernel { get; set; } = new();
        internal IReadOnlyList<AgentDefinition> Agents { get; } = DefaultAgents();
        private readonly GoalId goalId;
        private readonly TaskId plannerId;
        private readonly TaskId reviewerId;
        private readonly bool twoCriteria;
        internal Goal Goal => Kernel.GetGoal(goalId);
        internal TaskSpec Planner => Kernel.GetTask(goalId, plannerId);
        internal TaskSpec Reviewer => Kernel.GetTask(goalId, reviewerId);
        internal PlannerOperatorEvidenceConsistencyHold? Hold => Kernel.GetPlannerOperatorEvidenceConsistencyHold(goalId);
        internal Fixture(string? authority = null, bool twoCriteria = false, string criterion = Criterion,
            bool dispatchPlanner = true, IReadOnlyList<string>? criteria = null)
        {
            this.twoCriteria = twoCriteria;
            if (authority == "marker") criterion += " Operator owns observation.";
            var planner = new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner);
            var reviewer = new TaskSpec(TaskId.New(), "Review", AgentRole.Reviewer);
            plannerId = planner.Id;
            reviewerId = reviewer.Id;
            var goal = Kernel.CreateGoal("Keep operator evidence authoritative", [planner, reviewer]);
            goalId = goal.Id;
            Kernel.RecordGoalRefinement(goalId, new RefinedSpec(goal.Objective,
                criteria ?? (twoCriteria ? [criterion, WorkerCriterion] : [criterion]), VerificationClass.TestVerifiable, [], [])
            {
                OperatorOwnedAcceptanceCriteria = authority is "structured" or "postlanding" ? [criterion] : [],
                AcceptanceGateOwnedAcceptanceCriteria = authority == "acceptance" ? [criterion] : [],
                CriterionEvidenceDeclarations = authority == "postlanding"
                    ? [new(criterion, CriterionEvidencePhase.PostLanding,
                        new(CriterionObservationKind.Runtime, "Observe deployed behavior", "fixture deployment"), Atomic: true)] : []
            });
            Kernel.ActivateGoal(goalId, Agents);
            if (dispatchPlanner) DispatchPlan();
        }
        internal async Task CompletePlanAsync(bool useDispatch, string batch = Request, Action? beforeCompletion = null)
        {
            if (useDispatch)
            {
                if (Planner.LastDispatch is null) DispatchPlan();
                beforeCompletion?.Invoke();
                Plan(batch);
                return;
            }

            var provider = new Provider(batch + "\n" + Result, beforeCompletion);
            var runner = new AgentTaskRunner(Kernel, Agents, new InMemoryModelProviderRegistry([provider]));
            await runner.RunAsync(goalId, plannerId, TestContext.Current.CancellationToken);
            Assert.Equal(1, provider.Calls);
        }
        private void DispatchPlan()
        {
            var dispatchedAt = DateTimeOffset.UtcNow;
            if (Planner.LatestRetryAt is { } retriedAt && dispatchedAt <= retriedAt)
                dispatchedAt = retriedAt.AddTicks(1);
            Kernel.RecordTaskDispatch(goalId, plannerId, new TaskDispatchRecord("fixture", "plan", "C:\\fixture", dispatchedAt));
        }
        internal ProgressEvent[] PlannerEvents(ProgressKind kind) =>
            Goal.Timeline.Where(item => item.TaskId == plannerId && item.Kind == kind).ToArray();
        internal ProgressEvent[] CompletionMismatchNotes() => PlannerEvents(ProgressKind.TaskNote)
            .Where(note => note.Message.StartsWith(CompletionMismatchNote, StringComparison.Ordinal)).ToArray();
        internal ProgressEvent[] SetAsideNotes() => PlannerEvents(ProgressKind.TaskNote)
            .Where(note => note.Message.StartsWith(SetAside, StringComparison.Ordinal)).ToArray();
        internal void Plan(string batch = Request, int exitCode = 0) => Kernel.RecordDispatchExecutionResult(goalId, plannerId,
            new TaskVerificationRecord("plan", "C:\\fixture", exitCode, batch + "\n" + Result, "", DateTimeOffset.UtcNow,
                WorkerResultPresent: true, DispatchAttemptAt: Planner.LastDispatch!.DispatchedAt));
        internal void Map() => Kernel.MapCriterionEvidenceOwner(goalId, 0, 1, CriterionEvidenceOwner.Operator,
            "operator", "retained corpus observation", expectedCandidateSha: Candidate);
        internal void Reload() => Kernel = AgentOrchestratorKernel.FromSnapshot(
            JsonSerializer.Deserialize<OrchestratorSnapshot>(JsonSerializer.Serialize(Kernel.ExportSnapshot()))!);
        internal void DispatchReview() => Kernel.RecordTaskDispatch(goalId, reviewerId,
            new TaskDispatchRecord("fixture", "review", "C:\\fixture", DateTimeOffset.UtcNow));
        internal void Review(string workerVerdict = "met")
        {
            DispatchReview();
            Kernel.RecordDispatchBaseCommit(goalId, reviewerId, Candidate);
            var verdicts = "[{\"criterion_index\":0,\"verdict\":\"not-verifiable\",\"evidence\":\"Operator observation remains pending\"}" +
                (twoCriteria ? $",{{\"criterion_index\":1,\"verdict\":\"{workerVerdict}\",\"evidence\":\"Source checked\"}}" : "") + "]";
            var output = Result.Replace("END_WORKER_RESULT", "findings: []\ntouched_anchors: []\ncriteria_verdicts: " +
                verdicts + "\nverdict: pass\nEND_WORKER_RESULT", StringComparison.Ordinal);
            Kernel.RecordDispatchExecutionResult(goalId, reviewerId, new TaskVerificationRecord("review", "C:\\fixture", 0,
                output, "", DateTimeOffset.UtcNow, WorkerResultPresent: true, ReviewedCommit: Candidate,
                DispatchAttemptAt: Reviewer.LastDispatch!.DispatchedAt));
        }
    }
}
