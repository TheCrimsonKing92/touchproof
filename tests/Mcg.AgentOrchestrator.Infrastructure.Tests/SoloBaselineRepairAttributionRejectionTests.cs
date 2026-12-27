using Mcg.AgentOrchestrator.Infrastructure;
using Attribution = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionEvent;
using State = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionState;
using Transition = Mcg.AgentOrchestrator.Infrastructure.SoloRepairCheckTransitionKind;
using static SoloBaselineRepairAttributionModelTests;

public sealed class SoloBaselineRepairAttributionRejectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Terminal_wait_rejects_late_events_without_changing_any_column(bool accept)
    {
        using var model = new SoloRepairCheckTestDatabase();
        var wait = new Attribution.WaitObserved(Pair, Guid.NewGuid(), "Waiting", Request);
        Assert.Equal(State.AttributionWaiting, Apply(model, wait).State);
        var accepted = new Attribution.Accepted(Pair, Guid.NewGuid(), SoloRepairAttributionAcceptance.ExactReplacement);
        var expected = accept ? State.AttributionAccepted : State.AttributionEscalated;
        model.Clock.Advance(TimeSpan.FromMinutes(60));
        Attribution terminal = accept ? accepted : wait with { Tick = Guid.NewGuid() };
        Assert.Equal(expected, Apply(model, terminal).State);
        var before = Snapshot(model.Store);
        Assert.Equal(Transition.Replayed, Apply(model, terminal).Kind);

        model.Reopen();
        var proof = WriteProof(model.Store, Request, "passed");
        Attribution[] late =
        [
            wait with { Tick = Guid.NewGuid() },
            new Attribution.Unresolved(Pair, terminal.Tick, "Conflicting evidence on the same tick", Request),
            new Attribution.UnmovedPairPassed(Pair, Guid.NewGuid(), Request, proof),
            accepted with { Tick = Guid.NewGuid() }
        ];
        foreach (var observation in late)
        {
            var result = Apply(model, observation);
            Assert.Equal(expected, result.State);
            Assert.Equal(Transition.Rejected, result.Kind);
            Assert.Equal(SoloRepairAttributionRejection.AlreadyTerminal, result.Rejection);
            Assert.Equal(before, Snapshot(model.Store));
        }
    }

    [Fact]
    public void Late_terminal_event_cannot_supersede_a_different_pair_wait()
    {
        using var model = new SoloRepairCheckTestDatabase();
        var wait = new Attribution.WaitObserved(Pair, Guid.NewGuid(), "Waiting");
        Apply(model, wait);
        Apply(model, new Attribution.Accepted(Pair, Guid.NewGuid(), SoloRepairAttributionAcceptance.ExactReplacement));
        var current = Pair with { Main = "current-main" };
        Apply(model, wait with { Pair = current, Tick = Guid.NewGuid() });

        var late = wait with { Tick = Guid.NewGuid() };
        Assert.Equal(Transition.Rejected, Apply(model, late).Kind);
        Assert.Equal(State.AttributionWaiting, SoloBaselineRepairTransitions.ReadAttribution(model.Store, current).State);
        Assert.Equal(State.AttributionAccepted, Apply(model, new Attribution.CurrentPairObserved(late with { Tick = Guid.NewGuid() })).State);
        Assert.Equal(State.Superseded, SoloBaselineRepairTransitions.ReadAttribution(model.Store, current).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Timeout_or_unmoved_pass_retains_finding_and_grants_no_landing_evidence(bool unmovedPass)
    {
        using var model = new SoloRepairCheckTestDatabase();
        var finding = SoloRepairReplaySupport.Finding() with { Inherited = false, Reason = "Waiting for focused attribution" };
        var pair = new SoloRepairAttributionPair(Pair.Goal, SoloBaselineRepairStore.AttributionFindingKey(finding),
            finding.Candidate, finding.Main);
        var key = SoloBaselineRepairStore.AttributionKey(pair.Goal, finding, pair.Candidate, pair.Main);
        var identity = SoloBaselineRepairStore.FocusedProofIdentity(key, finding, pair.Candidate, pair.Main, true, true);
        var request = new SoloRepairAttributionRequest(key, identity, MovedPair: false);
        model.Store.Retain(pair.Goal, [finding]);
        var wait = new Attribution.WaitObserved(pair, Guid.NewGuid(), "Waiting", request);
        Assert.Equal(State.AttributionWaiting, Apply(model, wait).State);

        var passed = WriteProof(model.Store, request, "passed");
        var invalid = new Attribution.Accepted(pair, Guid.NewGuid(), SoloRepairAttributionAcceptance.MovedPairPass, request, passed);
        Assert.Equal(SoloRepairAttributionRejection.InvalidOutcome, Apply(model, invalid).Rejection);
        model.Clock.Advance(TimeSpan.FromMinutes(60));
        Attribution observation = unmovedPass
            ? new Attribution.UnmovedPairPassed(pair, Guid.NewGuid(), request, passed)
            : wait with { Tick = Guid.NewGuid() };
        Assert.Equal(State.AttributionEscalated, Apply(model, observation).State);
        Assert.Null(model.ClaimTime(key));
        Assert.Null(model.ResultJson(SoloBaselineRepairStore.NormalGateKey(pair.Goal, pair.Candidate, pair.Main)));
        var retained = Assert.Single(model.Store.ReadFindings(pair.Goal));
        Assert.Equal(finding.Key, retained.Key);
        Assert.False(model.Store.IsEvidenceCurrent(pair.Goal, [retained], pair.Candidate, pair.Main));
        Assert.False(model.Store.IsEvidenceCurrent(pair.Goal, [], pair.Candidate, pair.Main));
        Assert.Null(SoloBaselineRepairTransitions.ReadEscalatedAttribution(model.Store, pair.Goal, pair.Candidate, "another-main"));
    }

    [Fact]
    public void Staged_proof_with_the_wrong_request_identity_cannot_win_at_the_deadline()
    {
        using var model = new SoloRepairCheckTestDatabase();
        var wait = new Attribution.Unresolved(Pair, Guid.NewGuid(), "Conflicting evidence", Request);
        Assert.Equal(State.ProofUnresolved, Apply(model, wait).State);
        model.Apply(new SoloRepairCheckEvent.Claim(Request.Key));
        var receipt = WriteProof(model.Store, Request with { ProofIdentity = "different selection" }, "introduced");
        Assert.Equal(SoloRepairCheckState.ExecutionStaged,
            model.Apply(new SoloRepairCheckEvent.Stage(Request.Key, receipt)).State);
        model.Clock.Advance(TimeSpan.FromMinutes(60));
        var result = Apply(model, wait with { Tick = Guid.NewGuid() });
        Assert.Equal(State.AttributionEscalated, result.State);
        Assert.Null(result.Reconciled);
        Assert.Null(model.ResultJson(Request.Key));
        Assert.Equal(receipt.Proof, model.Store.ReadCheckExecution(Request.Key)?.Proof);
    }

    private static object[] Snapshot(SoloBaselineRepairStore store)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, "SELECT * FROM solo_repair_attribution_wait");
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        var row = new object[reader.FieldCount];
        Assert.Equal(row.Length, reader.GetValues(row));
        Assert.False(reader.Read());
        return row;
    }
}
