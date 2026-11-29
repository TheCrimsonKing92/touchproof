using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: all lifecycle state and the clock are private to each case.
public sealed class PostLandingPublicationMismatchTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bind_MixedCandidates_PreservesOpenDutyAndBindsMatchingDuties(bool reload)
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = kernel.CreateGoal("Keep mismatched publication visible");
        string[] criteria = ["Observe original candidate", "Observe landed candidate", "Observe any candidate"];
        var scope = new CriterionObservationScope(CriterionObservationKind.Runtime, "Observe activated behavior", "runtime");
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec("Observe", criteria,
            VerificationClass.RealWorldDependent, [], [])
        {
            OperatorOwnedAcceptanceCriteria = criteria,
            CriterionEvidenceDeclarations = criteria.Select(criterion =>
                new CriterionEvidenceDeclaration(criterion, CriterionEvidencePhase.PostLanding, scope, Atomic: true)).ToArray()
        });
        var original = new string('a', 40);
        var landed = new string('b', 40);
        // Reproduce an already-persisted candidate declaration, as in landing recovery.
        var snapshot = kernel.ExportGoalSnapshot(goal.Id);
        kernel.ReplaceGoalWithSnapshot(snapshot with
        {
            CriterionEvidenceObligations = snapshot.CriterionEvidenceObligations!.Select(duty => duty with
            {
                ExpectedCandidateSha = duty.CriterionIndex switch { 0 => original, 1 => landed.ToUpperInvariant(), _ => null }
            }).ToArray()
        });
        goal = kernel.GetGoal(goal.Id);
        var publication = new GoalPromotionFact(goal.Id.Value, landed, new string('c', 40),
            new string('d', 40), clock.UtcNow, GoalPromotionFact.SoloProvenance);

        kernel.BindPostLandingPublication(goal.Id, publication);
        if (reload)
        {
            kernel = AgentOrchestratorKernel.FromSnapshot(JsonSerializer.Deserialize<OrchestratorSnapshot>(
                JsonSerializer.Serialize(kernel.ExportSnapshot()))!);
            goal = kernel.GetGoal(goal.Id);
        }

        var open = Assert.Single(goal.UnpublishedPostLandingDuties);
        Assert.Equal(original, open.ExpectedCandidateSha);
        Assert.Equal(CriterionEvidenceState.Pending, open.State);
        Assert.Null(open.Publication);
        Assert.All(goal.CriterionEvidenceObligations.Where(duty => duty.Id != open.Id), duty =>
        {
            Assert.Equal(publication, duty.Publication);
            Assert.Equal(landed, duty.ExpectedCandidateSha);
        });
        var description = PostLandingOperatorCheck.DescribeOpen([], goal.UnpublishedPostLandingDuties);
        Assert.Contains(open.Id, description, StringComparison.Ordinal);
        Assert.Contains($"criterion {open.CriterionNumber}", description, StringComparison.Ordinal);
        Assert.Contains(original[..8], description, StringComparison.Ordinal);
        Assert.Equal(PostLandingOperatorCheck.DescribeOpen([]), PostLandingOperatorCheck.DescribeOpen([], []));
        var request = kernel.RequestHumanInputDeduplicated(goal.Id, null, "Observe the runtime",
            kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "operator",
            plannerEvidence: new PlannerEvidencePayload(1, "runtime-check", "post-landing", "operator",
                "Observe the runtime", "Requires activation", null, null, null)).Request;
        Assert.NotNull(PostLandingOperatorCheck.DescribeOpen([request]));
        Assert.Equal(PostLandingOperatorCheck.DescribeOpen([request]), PostLandingOperatorCheck.DescribeOpen([request], []));
        Assert.Equal(PostLandingOperatorCheck.DescribeOpen([request]) + "; " + description!["open post-landing operator check(s): ".Length..],
            PostLandingOperatorCheck.DescribeOpen([request], goal.UnpublishedPostLandingDuties));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RephaseAndRegate_BindsLandingPublicationAndAcceptsObservation(bool reload)
    {
        const string criterion = "Observe activated behavior";
        var scope = new CriterionObservationScope(CriterionObservationKind.Runtime, criterion, "runtime");
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var goal = kernel.CreateGoal("Observe after landing", [task]);
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec("Observe", [criterion], VerificationClass.RealWorldDependent, [], [])
        {
            OperatorOwnedAcceptanceCriteria = [criterion]
        });
        var original = new string('a', 40);
        var landed = new string('b', 40);
        clock.Advance();
        Assert.True(goal.BindOperatorEvidenceToWorkerCandidate(original, clock.UtcNow));
        var pinned = Assert.Single(goal.CriterionEvidenceObligations);
        Assert.Equal(original, pinned.ExpectedCandidateSha);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Completed, "Done");
        kernel.RecordTaskVerification(goal.Id, task.Id, new TaskVerificationRecord(
            "verify", "C:\\isolated", 0, "pass", "", clock.UtcNow));
        Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Gate candidate A"));
        Assert.True(kernel.ReconcileGoalAcceptanceVerified(goal.Id, "Candidate A passed"));

        clock.Advance();
        kernel.RephaseCriterionEvidenceObligation(goal.Id, pinned.Id, scope, "operator", "Observe after promotion");
        clock.Advance();
        Assert.False(goal.BindOperatorEvidenceToWorkerCandidate(landed, clock.UtcNow));
        Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Regate candidate B"));
        Assert.True(kernel.ReconcileGoalAcceptanceVerified(goal.Id, "Candidate B passed"));
        Assert.Equal(original, Assert.Single(goal.UnpublishedPostLandingDuties).ExpectedCandidateSha);

        clock.Advance();
        var publication = new GoalPromotionFact(goal.Id.Value, landed, new string('c', 40),
            new string('d', 40), clock.UtcNow, GoalPromotionFact.SoloProvenance);
        kernel.BindPostLandingPublication(goal.Id, publication);
        kernel.CompleteGoalFromMergeEvidence(goal.Id, publication.PromotedMainRevision, "Candidate B landed");
        if (reload)
        {
            kernel = AgentOrchestratorKernel.FromSnapshot(JsonSerializer.Deserialize<OrchestratorSnapshot>(
                JsonSerializer.Serialize(kernel.ExportSnapshot()))!, clock);
            goal = kernel.GetGoal(goal.Id);
        }

        var bound = Assert.Single(goal.OutstandingPostLandingDuties);
        Assert.Equal(pinned.Id, bound.Id);
        Assert.Equal(publication, bound.Publication);
        Assert.Equal(landed, bound.ExpectedCandidateSha);
        Assert.Empty(goal.UnpublishedPostLandingDuties);

        clock.Advance(TimeSpan.FromMinutes(3));
        var observation = new CriterionPostLandingObservation(publication.PromotedMainRevision, scope,
            "deployment-B", "Verified the running artifact", publication.PromotedAt.AddMinutes(1),
            publication.PromotedAt.AddMinutes(2), ActivationAttested: true, GoalId: goal.Id.Value, ObligationId: bound.Id);
        var recorded = kernel.RecordCriterionEvidence(goal.Id, bound.Id, bound.Owner, landed, "landing-observation",
            bound.RequiredScope, true, "Observed", observation, "operator", OperatorActorKind.Human);
        Assert.Equal(CriterionEvidenceState.Satisfied, recorded.State);
        Assert.Equal(observation, recorded.Observation);
        Assert.Equal("operator", recorded.ObservationActor);
        Assert.Equal(OperatorActorKind.Human, recorded.ObservationActorKind);
        Assert.True(recorded.HasSatisfiedEvidenceFor(landed));
        Assert.Empty(goal.OutstandingPostLandingDuties);
    }

    [Fact]
    public void Bind_SkipsDeclaredMismatchAndRefusesForeignPublication()
    {
        const string declared = "Observe the declared condition";
        const string rephased = "Observe the newly deferred condition";
        var scope = new CriterionObservationScope(CriterionObservationKind.Runtime, "Observe activated behavior", "runtime");
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = kernel.CreateGoal("Observe after landing");
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec("Observe", [declared, rephased], VerificationClass.RealWorldDependent, [], [])
        {
            OperatorOwnedAcceptanceCriteria = [declared, rephased],
            CriterionEvidenceDeclarations = [new(declared, CriterionEvidencePhase.PostLanding, scope, Atomic: true)]
        });
        var original = new string('a', 40);
        var landed = new string('b', 40);
        var snapshot = kernel.ExportGoalSnapshot(goal.Id);
        kernel.ReplaceGoalWithSnapshot(snapshot with
        {
            CriterionEvidenceObligations = snapshot.CriterionEvidenceObligations!
                .Select(duty => duty with { ExpectedCandidateSha = original }).ToArray()
        });
        goal = kernel.GetGoal(goal.Id);
        var moved = Assert.Single(goal.LandingPrerequisiteObligations);
        Assert.Equal(rephased, moved.Criterion);
        clock.Advance();
        kernel.RephaseCriterionEvidenceObligation(goal.Id, moved.Id, scope, "operator", "Observe after promotion");
        clock.Advance();
        var publication = new GoalPromotionFact(goal.Id.Value, landed, new string('c', 40),
            new string('d', 40), clock.UtcNow, GoalPromotionFact.SoloProvenance);
        var foreign = new GoalPromotionFact(GoalId.New().Value, publication.CandidateRevision, publication.PriorMainRevision,
            publication.PromotedMainRevision, publication.PromotedAt, publication.Provenance);

        Assert.Throws<InvalidOperationException>(() => kernel.BindPostLandingPublication(goal.Id, foreign));
        Assert.Equal(2, goal.UnpublishedPostLandingDuties.Count);
        Assert.All(goal.UnpublishedPostLandingDuties, duty => Assert.Equal(original, duty.ExpectedCandidateSha));

        kernel.BindPostLandingPublication(goal.Id, publication);

        var open = Assert.Single(goal.UnpublishedPostLandingDuties);
        Assert.Equal(declared, open.Criterion);
        Assert.Null(open.Publication);
        Assert.Equal(original, open.ExpectedCandidateSha);
        Assert.Equal(publication, goal.CriterionEvidenceObligations.Single(duty => duty.Id == moved.Id).Publication);
    }
}
