using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Due_attribution_wait_reconciles_timely_proof_then_escalates_unvisited(bool stage)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        var (store, coordinator, pair, request) = SeedWait(fixture, clock);
        var expired = pair with { FindingKey = "no-retained-finding" };
        SoloBaselineRepairTransitions.Apply(store, new Attribution.Unresolved(expired, Guid.NewGuid(), "No receipt"), clock);
        SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Claim(request.Key), clock);
        clock.Advance(Bound - TimeSpan.FromTicks(1));
        var receipt = WriteProof(store, request, "passed");
        if (stage)
            Assert.Equal(SoloRepairCheckState.ExecutionStaged, SoloBaselineRepairTransitions.Apply(store,
                new SoloRepairCheckEvent.Stage(request.Key, receipt), clock).State);
        clock.Advance(TimeSpan.FromTicks(1));
        var pass = Guid.NewGuid();
        coordinator.ObserveDue(pass);
        var timedOut = SoloBaselineRepairTransitions.ReadAttribution(store, expired);
        Assert.Equal(State.AttributionEscalated, timedOut.State);
        Assert.Contains("60-minute deadline", timedOut.Detail);
        Assert.Equal(State.AttributionAccepted, SoloBaselineRepairTransitions.ReadAttribution(store, pair).State);
        Assert.Equal("passed", store.ReadVerifiedCheck(request.Key, request.ProofIdentity)?.Outcome);
        var before = StoredRow(store, pair);
        coordinator.ObserveDue(pass);
        Assert.Equal(before, StoredRow(store, pair));
    }

    [Fact]
    public void Invalid_evidence_does_not_block_a_healthy_wait_at_its_deadline()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        var (store, coordinator, pair, _) = SeedWait(fixture, clock);
        using (var db = store.Open())
        using (var command = SoloBaselineRepairStore.Command(db,
            "UPDATE solo_repair_attribution_wait SET evidence = '[]' WHERE goal = $goal", ("$goal", pair.Goal)))
            Assert.Equal(1, command.ExecuteNonQuery());
        var healthy = pair with { FindingKey = "healthy" };
        SoloBaselineRepairTransitions.Apply(store, new Attribution.Unresolved(healthy, Guid.NewGuid(), "Waiting"), clock);
        clock.Advance(Bound);

        coordinator.ObserveDue(Guid.NewGuid());
        Assert.Equal(State.AttributionEscalated, SoloBaselineRepairTransitions.ReadAttribution(store, healthy).State);
        Assert.Equal("[]", StoredRow(store, pair).Evidence);
    }

    [Fact]
    public void Width_full_isolates_a_goal_fault_during_check_preparation()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        var launches = new List<string>();
        var reads = 0;
        var (_, coordinator, _, _) = SeedWait(fixture, clock, launches, () =>
        {
            reads++;
            throw new InvalidOperationException("Revision read failed.");
        });
        var policy = ConductorAutonomyPolicy.Permissive with { MaxConcurrentSoloRepairChecks = 1 };
        coordinator.ObserveDue(Guid.NewGuid(), policy, acceptanceWidthFull: true);
        Assert.True(reads > 0);
        Assert.Empty(launches);
    }

    [Theory]
    [InlineData(GoalStatus.Parked)]
    [InlineData(GoalStatus.WaitingForHuman)]
    [InlineData(GoalStatus.Failed)]
    [InlineData(GoalStatus.Active)]
    public void Width_full_ages_ineligible_parents_without_preparing_checks(GoalStatus status)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        var launches = new List<string>();
        var reads = 0;
        var (store, coordinator, pair, _) = SeedWait(fixture, clock, launches, () => reads++);
        fixture.Goal.SetStatus(status);
        var pass = Guid.NewGuid();

        coordinator.ObserveDue(pass, ConductorAutonomyPolicy.Permissive, acceptanceWidthFull: true);

        Assert.Equal(pass.ToString("D"), StoredRow(store, pair).Tick);
        Assert.Equal(0, reads);
        Assert.Empty(launches);
    }

    [Fact]
    public void Width_full_ages_a_verified_goal_outside_the_working_set_without_launch_or_queue()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        var launches = new List<string>();
        var (store, coordinator, pair, _) = SeedWait(fixture, clock, launches);
        fixture.Goal.SetStatus(GoalStatus.Verified);
        var scopedGoal = AttributedFailureDeveloperRouteTests.CompletedGoal(fixture.Kernel);
        var policy = ConductorAutonomyPolicy.Permissive with { MaxConcurrentSoloRepairChecks = 1 };
        var pass = Guid.NewGuid();

        var queued = coordinator.ObserveDue(pass, policy, acceptanceWidthFull: true,
            eligibleGoalIds: new HashSet<GoalId> { scopedGoal.Id });

        Assert.Equal(pass.ToString("D"), StoredRow(store, pair).Tick);
        Assert.Empty(queued);
        Assert.Empty(launches);
        Assert.Equal(0, coordinator.CountLiveCheckAttempts());
    }

    [Fact]
    public void Width_full_free_permit_launches_and_both_full_records_acceptance_queue()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        var launches = new List<string>();
        var (store, coordinator, pair, request) = SeedWait(fixture, clock, launches);
        var policy = ConductorAutonomyPolicy.Permissive with { MaxConcurrentSoloRepairChecks = 1 };
        var pass = Guid.NewGuid();
        coordinator.ObserveDue(pass);
        Assert.Empty(launches);
        Assert.Empty(coordinator.ObserveDue(pass, policy, acceptanceWidthFull: true));
        Assert.Single(launches);
        Assert.Equal(1, coordinator.CountLiveCheckAttempts());
        var row = StoredRow(store, pair);
        coordinator.ObserveDue(pass, policy, acceptanceWidthFull: true);
        Assert.Single(launches);
        Assert.Equal(row, StoredRow(store, pair));

        var sibling = AttributedFailureDeveloperRouteTests.CompletedGoal(fixture.Kernel);
        var finding = Assert.Single(store.ReadFindings(pair.Goal));
        store.Retain(sibling.Id.Value, [finding]);
        var other = pair with { Goal = sibling.Id.Value };
        var (key, allow) = store.ResolveAttributionRequest(other.Goal, finding, other.Candidate, other.Main);
        Assert.NotEqual(request.Key, key);
        var otherRequest = new SoloRepairAttributionRequest(key,
            SoloBaselineRepairStore.FocusedProofIdentity(key, finding, other.Candidate, other.Main, true, allow), true);
        var initial = SoloBaselineRepairTransitions.Apply(store,
            new Attribution.WaitObserved(other, Guid.NewGuid(), "Waiting", otherRequest), clock);
        clock.Advance(TimeSpan.FromMinutes(1));
        var next = Guid.NewGuid();
        var queued = coordinator.ObserveDue(next, policy, acceptanceWidthFull: true);
        Assert.Equal(ConductorHoldOwner.AcceptanceQueue, queued[sibling.Id]);
        Assert.Single(launches);
        Assert.Equal(next.ToString("D"), StoredRow(store, other).Tick);
        Assert.Equal(initial.FirstWaitAt, SoloBaselineRepairTransitions.ReadAttribution(store, other).FirstWaitAt);
    }

    [Theory]
    [InlineData(GoalStatus.Completed)]
    [InlineData(GoalStatus.Cancelled)]
    [InlineData(GoalStatus.Superseded)]
    public void Terminal_parent_withdraws_open_attribution_and_replay_is_unchanged(GoalStatus status)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        var (store, coordinator, pair, _) = SeedWait(fixture, clock);
        var other = pair with { FindingKey = "unresolved" };
        SoloBaselineRepairTransitions.Apply(store, new Attribution.Unresolved(other, Guid.NewGuid(), "Missing proof"), clock);
        fixture.Goal.SetStatus(status);
        clock.Advance(Bound);
        var pass = Guid.NewGuid();
        coordinator.ObserveDue(pass);
        foreach (var wait in new[] { pair, other })
        {
            var row = StoredRow(store, wait);
            Assert.Equal(nameof(State.Withdrawn), row.State);
            Assert.Contains(status.ToString(), row.Detail);
            Assert.Equal(clock.GetUtcNow().UtcTicks, row.At);
            coordinator.ObserveDue(pass);
            Assert.Equal(row, StoredRow(store, wait));
            Assert.Equal(State.Withdrawn, SoloBaselineRepairTransitions.Apply(store,
                new Attribution.WaitObserved(wait, Guid.NewGuid(), "Late evidence"), clock).State);
            Assert.Equal(row, StoredRow(store, wait));
        }
    }

    private static (SoloBaselineRepairStore Store, SoloBaselineRepairCoordinator Coordinator,
        SoloRepairAttributionPair Pair, SoloRepairAttributionRequest Request) SeedWait(
        SoloAttributedFailureRouteFixture fixture, TimeProvider clock, List<string>? launches = null,
        Action? beforeRevisionRead = null)
    {
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName), clock);
        var goal = fixture.Goal.Id.Value;
        var finding = SoloRepairReplaySupport.Finding() with
        {
            Candidate = new string('c', 40), Main = fixture.Context.MainSha, Baseline = fixture.Context.MainSha,
            Inherited = false, Reason = "capture unavailable"
        };
        store.Retain(goal, [finding]);
        var pair = new SoloRepairAttributionPair(goal, SoloBaselineRepairStore.AttributionFindingKey(finding),
            fixture.Context.CandidateSha, finding.Main);
        var (key, allow) = store.ResolveAttributionRequest(goal, finding, pair.Candidate, pair.Main);
        var request = new SoloRepairAttributionRequest(key,
            SoloBaselineRepairStore.FocusedProofIdentity(key, finding, pair.Candidate, pair.Main, true, allow), true);
        Assert.Equal(State.AttributionWaiting, SoloBaselineRepairTransitions.Apply(store,
            new Attribution.WaitObserved(pair, Guid.NewGuid(), "Waiting", request), clock).State);
        var attempts = new SoloRepairCheckAttemptCoordinator(workspace,
            new DotnetBuildStorageRoot(Path.Combine(workspace.OrchestratorDirectory, "build")),
            launch: (path, _) =>
            {
                Assert.NotNull(launches);
                launches.Add(path);
                return new SoloRepairCheckLaunch(1, new SpawnProcessIdentity(1, clock.GetUtcNow(), "fixture-repair-check"));
            }, classifyHolder: _ => SpawnTrackedProcessStatus.LiveMatch, clock: clock);
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel,
            new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root), _ =>
            {
                beforeRevisionRead?.Invoke();
                return new(pair.Candidate, pair.Main);
            },
            _ => null, () => throw new InvalidOperationException("Unexpected failure routing."),
            _ => new(WorkspaceExists: true), (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException("Unexpected inline check."), checkAttempts: attempts,
            readRecheckScope: (_, _, _) => SoloRepairRecheckScope.Unknown, clock: clock,
            checkMainMergeBase: (_, _, _) => true);
        return (store, coordinator, pair, request);
    }

    private static (string State, string Tick, string Observation, string Evidence, string? Detail, long? At)
        StoredRow(SoloBaselineRepairStore store, SoloRepairAttributionPair pair)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT state, last_tick, observation_id, evidence, disposition_detail, disposition_at_utc_ticks
            FROM solo_repair_attribution_wait
            WHERE goal = $goal AND finding_key = $finding AND candidate = $candidate AND main = $main
            """, ("$goal", pair.Goal), ("$finding", pair.FindingKey), ("$candidate", pair.Candidate), ("$main", pair.Main));
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt64(5));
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
