using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Fixture = AttributionResolutionIntentTests.Fixture;

// Parallel-safe: each case owns its state and intent stores.
public sealed class AttributionResolutionIntentRejectionTests
{
    [Theory]
    [InlineData("stale-pair", "no-unresolved-attribution-at-current-pair")]
    [InlineData("no-escalation", "no-unresolved-attribution-at-current-pair")]
    [InlineData("no-live-pair", "no-unresolved-attribution-at-current-pair")]
    [InlineData("empty-explanation", "explanation-empty")]
    [InlineData("missing-evidence", "evidence-missing")]
    [InlineData("blank-reference", "evidence-reference-blank")]
    public async Task InvalidIntent_RejectsWithoutChangingAttributionOrAdmission(string scenario, string reason)
    {
        using var fixture = new Fixture(escalate: scenario != "no-escalation");
        var originalPair = fixture.LivePair!;
        var originalDecline = fixture.AdmissionDecline(originalPair);
        Assert.Equal(scenario == "no-escalation" ? SoloHoldReasons.RepairPending : SoloHoldReasons.RepairEvidenceRequired,
            originalDecline);
        var attribution = fixture.ReadAttribution();
        var intent = await fixture.Enqueue("retired", scenario == "empty-explanation" ? " \n" : Fixture.Explanation,
            scenario switch
            {
                "missing-evidence" => [],
                "blank-reference" => [Fixture.Evidence[0], " "],
                _ => Fixture.Evidence
            });
        if (scenario == "stale-pair") fixture.LivePair = originalPair with { MainRevision = new string('1', 40) };
        if (scenario == "no-live-pair") fixture.LivePair = null;
        var currentDecline = fixture.LivePair is { } pair ? fixture.AdmissionDecline(pair) : null;

        var rejected = await fixture.ApplyTick(intent, OperatorIntentStatus.Rejected);

        Assert.Equal($"Rejected resolve-attribution: {reason}", rejected.Outcome);
        Assert.Equal(attribution, fixture.ReadAttribution());
        Assert.Null(fixture.ReadResolution());
        Assert.Equal(fixture.Finding.Key, Assert.Single(fixture.Store.ReadRepairCandidates(fixture.Goal.Id.Value).Active).Key);
        Assert.Equal(originalDecline, fixture.AdmissionDecline(originalPair));
        if (fixture.LivePair is { } current) Assert.Equal(currentDecline, fixture.AdmissionDecline(current));
    }

    [Theory]
    [InlineData("retired")]
    [InlineData("inherited")]
    public async Task DistinctIntent_RejectsAfterFirstResolutionAndPreservesItsEffects(string secondResolution)
    {
        using var fixture = new Fixture();
        var first = await fixture.Enqueue("retired", Fixture.Explanation, Fixture.Evidence);
        await fixture.ApplyTick(first, OperatorIntentStatus.Applied);
        var firstRow = fixture.ReadAttribution();
        Assert.Equal(SoloRepairAttributionState.AttributionAccepted, firstRow.State);
        Assert.Null(fixture.AdmissionDecline(fixture.LivePair!));
        var duplicate = await fixture.Enqueue(secondResolution, "A later explanation", ["different-reference"]);

        var rejected = await fixture.ApplyTick(duplicate, OperatorIntentStatus.Rejected);

        Assert.Equal("Rejected resolve-attribution: no-unresolved-attribution-at-current-pair", rejected.Outcome);
        Assert.Equal(firstRow, fixture.ReadAttribution());
        var recorded = Assert.IsType<SoloRepairOperatorResolution>(fixture.ReadResolution());
        Assert.Equal(first.Id, recorded.IntentId);
        Assert.Equal("retired", recorded.Resolution);
        Assert.Equal(Fixture.Explanation, recorded.Explanation);
        Assert.Equal(Fixture.Evidence, recorded.Evidence);
        Assert.Null(fixture.AdmissionDecline(fixture.LivePair!));
        Assert.Empty(fixture.Store.ReadDependencies(fixture.Goal.Id.Value));
    }
}
