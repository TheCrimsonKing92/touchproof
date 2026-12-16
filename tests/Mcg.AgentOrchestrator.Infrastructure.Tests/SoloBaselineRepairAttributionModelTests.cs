using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Attribution = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionEvent;
using State = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionState;
using Transition = Mcg.AgentOrchestrator.Infrastructure.SoloRepairCheckTransitionKind;

public sealed class SoloBaselineRepairAttributionModelTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(60);
    internal static readonly SoloRepairAttributionPair Pair = new("goal", "finding", "candidate", "main");
    internal static readonly SoloRepairAttributionRequest Request = new("request", "identity", MovedPair: false);

    [Theory]
    [InlineData("Requested", false)]
    [InlineData("Claimed", false)]
    [InlineData("ExecutionStaged", false)]
    [InlineData("Requested", true)]
    public void First_wait_survives_replay_and_restart_and_escalates_at_the_bound(string stage, bool unresolved)
    {
        using var model = new SoloRepairCheckTestDatabase();
        var first = Guid.NewGuid();
        var wait = unresolved
            ? (Attribution)new Attribution.Unresolved(Pair, first, "Missing verifier evidence", Request)
            : new Attribution.WaitObserved(Pair, first, "Waiting for focused verifier", Request);
        var expected = unresolved ? State.ProofUnresolved : State.AttributionWaiting;
        var anchor = model.Clock.GetUtcNow().UtcTicks;
        Assert.Equal(new(Transition.Applied, expected, FirstWaitAt: anchor), Apply(model, wait));
        Assert.Equal(new(Transition.Replayed, expected, FirstWaitAt: anchor), Apply(model, wait));

        model.Clock.Advance(TimeSpan.FromMinutes(10));
        if (stage is "Claimed" or "ExecutionStaged")
            Assert.Equal(SoloRepairCheckState.Claimed, model.Apply(new SoloRepairCheckEvent.Claim(Request.Key)).State);
        if (stage == "ExecutionStaged")
            Assert.Equal(SoloRepairCheckState.ExecutionStaged, model.Apply(new SoloRepairCheckEvent.Stage(
                Request.Key, new("unresolved", "Staged without conclusive proof", []))).State);
        model.Reopen();
        model.Clock.Advance(Bound - TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1));
        Assert.Equal(expected, Apply(model, wait with { Tick = Guid.NewGuid() }).State);
        Assert.Equal(anchor, SoloBaselineRepairTransitions.ReadAttribution(model.Store, Pair).FirstWaitAt);

        model.Clock.Advance(TimeSpan.FromTicks(1));
        var escalated = Apply(model, wait with { Tick = Guid.NewGuid() });
        Assert.Equal(State.AttributionEscalated, escalated.State);
        Assert.Equal(anchor, escalated.FirstWaitAt);
        Assert.Contains("60-minute deadline", escalated.Detail);
        var evidence = ReadEvidence(model.Store, Pair);
        Assert.Equal(stage, evidence.GetProperty("Stage").GetString());
        Assert.Equal(unresolved ? "Missing verifier evidence" : "Waiting for focused verifier",
            evidence.GetProperty("Detail").GetString());
    }

    [Theory]
    [InlineData("introduced", false, false, false)]
    [InlineData("inherited", true, false, false)]
    [InlineData("inherited", true, true, false)]
    [InlineData("passed", false, true, false)]
    [InlineData("introduced", false, true, true)]
    public void Recovered_proof_one_clock_tick_before_deadline_is_accepted(
        string outcome, bool stage, bool observeAtDeadline, bool temporary)
    {
        using var model = new SoloRepairCheckTestDatabase();
        var request = Request with { MovedPair = outcome == "passed" };
        var wait = new Attribution.WaitObserved(Pair, Guid.NewGuid(), "Waiting for focused verifier", request);
        var anchor = model.Clock.GetUtcNow().UtcTicks;
        Assert.Equal(State.AttributionWaiting, Apply(model, wait).State);
        model.Apply(new SoloRepairCheckEvent.Claim(request.Key));
        model.Clock.Advance(Bound - TimeSpan.FromTicks(1));
        var receipt = WriteProof(model.Store, request, outcome);
        if (temporary)
        {
            var path = Assert.IsType<string>(receipt.Proof?.Path);
            File.Move(path, path + ".tmp");
        }
        if (stage)
            Assert.Equal(SoloRepairCheckState.ExecutionStaged, model.Apply(new SoloRepairCheckEvent.Stage(request.Key, receipt)).State);
        Assert.Null(model.ResultJson(request.Key));
        model.Reopen();
        if (observeAtDeadline) model.Clock.Advance(TimeSpan.FromTicks(1));

        var observation = wait with { Tick = Guid.NewGuid() };
        var reconciled = Apply(model, observation);
        var proof = Assert.IsType<SoloRepairCheckReceipt>(reconciled.Reconciled);
        Assert.Equal(receipt.Proof, proof.Proof);
        var accepted = reconciled;
        if (outcome != "passed")
        {
            Assert.Equal(State.AttributionWaiting, reconciled.State);
            Apply(model, observation); // Observe the now-committed check stage.
            var replay = Apply(model, observation);
            Assert.Equal(Transition.Replayed, replay.Kind);
            Assert.Equal(proof.Proof, replay.Reconciled?.Proof);
            accepted = Apply(model, new Attribution.Accepted(Pair, observation.Tick,
                SoloRepairAttributionAcceptance.Classified, request, proof));
        }
        Assert.Equal(State.AttributionAccepted, accepted.State);
        Assert.Equal(anchor, accepted.FirstWaitAt);
        Assert.Equal(outcome, model.Store.ReadVerifiedCheck(request.Key, request.ProofIdentity)?.Outcome);
        Assert.Null(model.Store.ReadCheckExecution(request.Key));
        Assert.Null(SoloBaselineRepairTransitions.ReadEscalatedAttribution(model.Store, Pair.Goal, Pair.Candidate, Pair.Main));
    }

    [Fact]
    public void Unmoved_pass_escalates_on_its_first_tick_with_the_disputed_proof()
    {
        using var model = new SoloRepairCheckTestDatabase();
        var wait = new Attribution.WaitObserved(Pair, Guid.NewGuid(), "Waiting", Request);
        Assert.Equal(State.AttributionWaiting, Apply(model, wait).State);
        var proof = WriteProof(model.Store, Request, "passed");
        var passed = new Attribution.UnmovedPairPassed(Pair, Guid.NewGuid(), Request, proof);

        var escalated = Apply(model, passed);
        Assert.Equal(Transition.Applied, escalated.Kind);
        Assert.Equal(State.AttributionEscalated, escalated.State);
        Assert.Contains("FocusedPassedOnUnmovedPair", escalated.Detail);
        Assert.Equal(proof.Proof?.Sha256, ReadEvidence(model.Store, Pair).GetProperty("Proof").GetProperty("Sha256").GetString());
        Assert.Equal(Transition.Replayed, Apply(model, passed).Kind);
        Assert.Null(model.ClaimTime(Request.Key));
    }

    [Fact]
    public void Pair_moves_and_reopen_preserve_the_wait_until_acceptance()
    {
        using var model = new SoloRepairCheckTestDatabase();
        var wait = new Attribution.WaitObserved(Pair, Guid.NewGuid(), "Waiting");
        var first = Apply(model, wait);
        var moved = Pair with { Main = "new-main" };
        model.Clock.Advance(TimeSpan.FromMinutes(30));
        var next = Apply(model, wait with { Pair = moved, Tick = Guid.NewGuid() });
        Assert.Equal(State.AttributionWaiting, next.State);
        Assert.Equal(first.FirstWaitAt, next.FirstWaitAt);
        Assert.Equal(State.Superseded, SoloBaselineRepairTransitions.ReadAttribution(model.Store, Pair).State);
        model.Reopen();
        model.Clock.Advance(TimeSpan.FromMinutes(10));
        var returned = Apply(model, wait with { Tick = Guid.NewGuid() });
        Assert.Equal(State.AttributionWaiting, returned.State);
        Assert.Equal(first.FirstWaitAt, returned.FirstWaitAt);

        Assert.Equal(State.AttributionAccepted, Apply(model, new Attribution.Accepted(
            moved, Guid.NewGuid(), SoloRepairAttributionAcceptance.ExactReplacement)).State);
        model.Clock.Advance(TimeSpan.FromMinutes(20));
        var newPair = Pair with { Main = "post-acceptance-main" };
        var newWait = Apply(model, wait with { Pair = newPair, Tick = Guid.NewGuid() });
        Assert.Equal(State.AttributionWaiting, newWait.State);
        Assert.Equal(model.Clock.GetUtcNow().UtcTicks, newWait.FirstWaitAt);
        Assert.Equal(State.AttributionAccepted, SoloBaselineRepairTransitions.ReadAttribution(model.Store, moved).State);
    }

    internal static SoloRepairAttributionTransitionOutcome Apply(SoloRepairCheckTestDatabase model, Attribution observation) =>
        SoloBaselineRepairTransitions.Apply(model.Store, observation, model.Clock);

    internal static SoloRepairCheckReceipt WriteProof(SoloBaselineRepairStore store, SoloRepairAttributionRequest request, string outcome)
    {
        var root = Directory.CreateDirectory(store.ResultDirectory(request.Key)).FullName;
        var artifact = Path.Combine(root, "focused.trx");
        var payload = new byte[] { 1, 2, 3 };
        File.WriteAllBytes(artifact, payload);
        var receipt = new SoloRepairCheckReceipt(outcome, "Focused test evidence",
            [new(artifact, SoloBaselineRepairStore.Digest(payload))], CandidateArtifacts: [])
            { LaneEnvironmentVerified = true };
        var path = Path.Combine(root, "focused-result.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new SoloRepairVerifierResult(request.ProofIdentity, receipt, ProjectBound: true));
        File.WriteAllBytes(path, bytes);
        return receipt with { Proof = new(path, SoloBaselineRepairStore.Digest(bytes)) };
    }

    internal static JsonElement ReadEvidence(SoloBaselineRepairStore store, SoloRepairAttributionPair pair)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT evidence FROM solo_repair_attribution_wait
            WHERE goal = $goal AND finding_key = $finding AND candidate = $candidate AND main = $main
            """, ("$goal", pair.Goal), ("$finding", pair.FindingKey), ("$candidate", pair.Candidate), ("$main", pair.Main));
        using var json = JsonDocument.Parse(Assert.IsType<string>(command.ExecuteScalar()));
        return json.RootElement.Clone();
    }
}
