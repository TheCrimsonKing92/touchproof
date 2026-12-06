using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: every case owns its kernel and uses a fixed clock.
public sealed class CriterionEvidencePublicationBindingTests
{
    private const string Actor = "landing-operator";
    private const string Reason = "Recover evidence for the published artifact";
    private static readonly string OlderCandidate = new('a', 40);
    private static readonly DateTimeOffset RefinedAt = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset BoundAt = RefinedAt.AddMinutes(5);

    [Fact]
    public void Bind_StrandedDuty_BindsOnlyNamedDutyAndEnablesObservation()
    {
        var (_, goal, publication) = CreateGoal();
        var original = goal.CriterionEvidenceObligations[0];
        var other = goal.CriterionEvidenceObligations[1];
        Assert.Equal(OlderCandidate, original.ExpectedCandidateSha);
        Assert.Null(original.Publication);

        var bound = goal.BindPostLandingDutyToPublication(original.Id, publication, Actor, Reason, BoundAt);

        Assert.Equal(publication, bound.Publication);
        Assert.Equal(publication.CandidateRevision, bound.ExpectedCandidateSha);
        Assert.Equal(CriterionEvidenceState.Pending, bound.State);
        Assert.Equal($"{original.Provenance}; publication bound to landing by {Actor} at {BoundAt:u}; reason={Reason}",
            bound.Provenance);
        Assert.Equal(other, goal.CriterionEvidenceObligations[1]);

        var observed = Record(goal, bound, publication, passed: true);
        Assert.Equal(CriterionEvidenceState.Satisfied, observed.State);
        Assert.True(observed.HasSatisfiedEvidenceFor(publication.CandidateRevision));
    }

    [Fact]
    public void Bind_ActiveGoal_RefusesWithoutChangingDuty()
    {
        var (_, goal, publication) = CreateGoal(completed: false);
        AssertRefused(goal, publication, "Completed goal");
    }

    [Fact]
    public void Bind_ForeignPublication_RefusesWithoutChangingDuty()
    {
        var (_, goal, _) = CreateGoal();
        AssertRefused(goal, PublicationFor(GoalId.New()), "another goal");
    }

    [Fact]
    public void Bind_SupersededDuty_RefusesWithoutChangingDuty()
    {
        var (_, goal, publication) = CreateGoal();
        goal.SupersedeCriterionEvidenceObligation(goal.CriterionEvidenceObligations[0].Id, Actor, Reason, BoundAt, null);

        AssertRefused(goal, publication, "Superseded");
    }

    [Fact]
    public void Bind_PublishedDuty_RefusesWithoutChangingDuty()
    {
        var (_, goal, publication) = CreateGoal();
        goal.BindPostLandingDutyToPublication(goal.CriterionEvidenceObligations[0].Id, publication, Actor, Reason, BoundAt);

        AssertRefused(goal, publication, "already published");
    }

    [Theory]
    [InlineData(false, "already has a receipt")]
    [InlineData(true, "has prior receipts")]
    public void Bind_ReceiptBearingDuty_RefusesWithoutChangingDuty(bool archived, string condition)
    {
        var (kernel, goal, publication) = CreateGoal();
        var original = goal.CriterionEvidenceObligations[0];
        var bound = goal.BindPostLandingDutyToPublication(original.Id, publication, Actor, Reason, BoundAt);
        var recorded = Record(goal, bound, publication, passed: false);
        if (archived)
        {
            var snapshot = kernel.ExportGoalSnapshot(goal.Id);
            kernel.ReplaceGoalWithSnapshot(snapshot with
            {
                CriterionEvidenceObligations = [bound with { PriorReceipts = recorded.ArchiveCurrentReceipt() },
                    goal.CriterionEvidenceObligations[1]]
            });
            goal = kernel.GetGoal(goal.Id);
        }

        AssertRefused(goal, publication, condition);

        // Restore rejects unpublished post-landing duties carrying receipts. Exercise that guard directly.
        var unpublished = goal.CriterionEvidenceObligations[0] with { Publication = null };
        var error = Assert.Throws<InvalidOperationException>(() =>
            Goal.ValidatePublicationBinding(goal.Status, goal.Id.Value, unpublished, publication, RefinedAt));
        Assert.Contains(condition, error.Message, StringComparison.Ordinal);
    }

    private static void AssertRefused(Goal goal, GoalPromotionFact publication, string condition)
    {
        var before = JsonSerializer.Serialize(goal.CriterionEvidenceObligations);
        var error = Assert.Throws<InvalidOperationException>(() => goal.BindPostLandingDutyToPublication(
            goal.CriterionEvidenceObligations[0].Id, publication, Actor, Reason, BoundAt));

        Assert.Contains(condition, error.Message, StringComparison.Ordinal);
        Assert.Equal(before, JsonSerializer.Serialize(goal.CriterionEvidenceObligations));
    }

    private static CriterionEvidenceObligation Record(
        Goal goal, CriterionEvidenceObligation duty, GoalPromotionFact publication, bool passed)
    {
        var observation = new CriterionPostLandingObservation(publication.PromotedMainRevision, duty.ObservationScope!,
            "deployment", "Verified the running artifact", publication.PromotedAt.AddMinutes(1),
            publication.PromotedAt.AddMinutes(2), ActivationAttested: true, GoalId: goal.Id.Value, ObligationId: duty.Id);
        return goal.RecordCriterionEvidence(duty.Id, duty.Owner, publication.CandidateRevision, "runtime-receipt",
            duty.RequiredScope, passed, "Checked runtime condition", BoundAt.AddMinutes(1), observation, Actor);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal, GoalPromotionFact Publication) CreateGoal(bool completed = true)
    {
        var kernel = new AgentOrchestratorKernel(new FixedClock(RefinedAt));
        var goal = kernel.CreateGoal("Observe after landing");
        string[] criteria = ["Observe first runtime condition", "Observe second runtime condition"];
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec("Observe", criteria, VerificationClass.RealWorldDependent, [], [])
        {
            OperatorOwnedAcceptanceCriteria = criteria,
            CriterionEvidenceDeclarations = criteria.Select(criterion => new CriterionEvidenceDeclaration(criterion,
                CriterionEvidencePhase.PostLanding, new(CriterionObservationKind.Runtime, criterion, "runtime"), Atomic: true)).ToArray()
        });
        var snapshot = kernel.ExportGoalSnapshot(goal.Id);
        kernel.ReplaceGoalWithSnapshot(snapshot with
        {
            Status = completed ? GoalStatus.Completed : snapshot.Status,
            CriterionEvidenceObligations = snapshot.CriterionEvidenceObligations!
                .Select(duty => duty with { ExpectedCandidateSha = OlderCandidate }).ToArray()
        });
        return (kernel, kernel.GetGoal(goal.Id), PublicationFor(goal.Id));
    }

    private static GoalPromotionFact PublicationFor(GoalId goalId) =>
        new(goalId.Value, new string('b', 40), new string('c', 40), new string('d', 40),
            RefinedAt.AddMinutes(1), GoalPromotionFact.SoloProvenance);

    private sealed record FixedClock(DateTimeOffset UtcNow) : IClock;
}
