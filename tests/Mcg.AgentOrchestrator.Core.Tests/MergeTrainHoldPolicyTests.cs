using Mcg.AgentOrchestrator.Core;

public sealed class MergeTrainHoldPolicyTests
{
    private const string TrainId = "merge-train-v2:test-train";
    private const string Detail = "Observed hold detail.";
    private static readonly MergeTrainHoldFacts Facts = new("post-gate-branch-changed", TrainId, Detail);

    [Theory]
    [InlineData("stable-slot-lease-unavailable", 1, "Merge train held: stable acceptance slot lease was not acquired.", "", "")]
    [InlineData("post-gate-receipt-invalidated", 2, "Merge train held: post-gate Ready projection invalidated the receipt.", "", "")]
    [InlineData("post-gate-branch-changed", 3, "Merge train held: a goal branch changed after the gate.", "", "")]
    [InlineData("landing-did-not-advance-main", 4, "Merge train held: landing did not advance main.", "RetryableHold", "Landing blocked.")]
    [InlineData("cohort-gate-in-flight", 5, "Merge train held: cohort gate is in flight.", "", "")]
    public void DecisionRecordsCauseAndRoundTripsFacts(
        string cause, int rung, string reason, string landingOutcome, string landingMessage)
    {
        var facts = new MergeTrainHoldFacts(cause, TrainId, Detail, landingOutcome, landingMessage);
        var decision = MergeTrainHoldPolicy.Evaluate(facts);
        var recorded = decision.ToRecord();

        Assert.Equal("merge-train-hold", recorded.Stage);
        Assert.Equal("Hold", recorded.Action);
        Assert.Equal(rung, recorded.Rung);
        Assert.Equal(cause, recorded.DiscriminatingEvidence);
        Assert.Equal($"{reason} {Detail}", recorded.Reason);
        Assert.Equal<PolicyDecisionFact>([
            new("cause", cause), new("trainId", TrainId), new("detail", Detail),
            new("landingOutcome", landingOutcome), new("landingMessage", landingMessage)
        ], recorded.Facts);
        Assert.Equal(facts, MergeTrainHoldFacts.FromRecordedFacts(recorded.Facts));
        var replayed = MergeTrainHoldFacts.FromRecordedFacts(recorded.Facts.Reverse().ToArray());
        Assert.Equal(decision, MergeTrainHoldPolicy.Evaluate(replayed));
    }

    [Fact]
    public void InFlightBeforeMaterialization_RoundTripsWithoutTrainIdentity()
    {
        var facts = new MergeTrainHoldFacts("cohort-gate-in-flight", "", Detail);

        var recorded = MergeTrainHoldPolicy.Evaluate(facts).ToRecord();

        Assert.Equal("", Assert.Single(recorded.Facts, fact => fact.Name == "trainId").Value);
        Assert.Equal(facts, MergeTrainHoldFacts.FromRecordedFacts(recorded.Facts));
    }

    [Fact]
    public void ReplayRejectsWrongFactCount()
    {
        var facts = Facts.ToRecordedFacts();
        const string expected = "Merge train hold replay requires exactly five named facts.";

        Assert.Equal(expected, Assert.Throws<InvalidOperationException>(() =>
            MergeTrainHoldFacts.FromRecordedFacts(facts.Skip(1).ToArray())).Message);
        Assert.Equal(expected, Assert.Throws<InvalidOperationException>(() =>
            MergeTrainHoldFacts.FromRecordedFacts([.. facts, new("extra", "")])).Message);
    }

    [Fact]
    public void ReplayRejectsDuplicateAndMissingNamesAtExpectedCount()
    {
        var facts = Facts.ToRecordedFacts().ToArray();
        facts[0] = facts[1];
        Assert.Equal("Duplicate merge train hold fact 'trainId'.", Assert.Throws<InvalidOperationException>(() =>
            MergeTrainHoldFacts.FromRecordedFacts(facts)).Message);

        facts[0] = new("unrecognized", Facts.Cause);
        Assert.Equal("Missing merge train hold fact 'cause'.", Assert.Throws<InvalidOperationException>(() =>
            MergeTrainHoldFacts.FromRecordedFacts(facts)).Message);
    }

    [Theory]
    [InlineData("unknown", TrainId, "", "")]
    [InlineData("post-gate-branch-changed", "", "", "")]
    [InlineData("post-gate-branch-changed", TrainId, "RetryableHold", "")]
    [InlineData("post-gate-branch-changed", TrainId, "", "Landing blocked.")]
    [InlineData("landing-did-not-advance-main", TrainId, "", "Landing blocked.")]
    [InlineData("landing-did-not-advance-main", TrainId, "Advanced", "Landing advanced.")]
    public void ReplayAndEvaluationRejectInconsistentFacts(
        string cause, string trainId, string landingOutcome, string landingMessage)
    {
        var facts = new MergeTrainHoldFacts(cause, trainId, Detail, landingOutcome, landingMessage);

        Assert.Throws<InvalidOperationException>(() => MergeTrainHoldPolicy.Evaluate(facts));
        Assert.Throws<InvalidOperationException>(() => MergeTrainHoldFacts.FromRecordedFacts(facts.ToRecordedFacts()));
    }
}
