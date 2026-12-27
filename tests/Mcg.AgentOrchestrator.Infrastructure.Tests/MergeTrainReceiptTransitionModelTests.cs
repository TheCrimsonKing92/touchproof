using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using static Mcg.AgentOrchestrator.Infrastructure.MergeTrainReceiptTransitions;

public sealed class MergeTrainReceiptTransitionModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly Generation Receipt = new("train-receipt", Start);
    private static readonly Intent Landing = new("commit", "prior", Start);

    private static PassDecision Deferred(string reason = "NotSelected selection=none") =>
        new(Guid.NewGuid(), DecisionKind.Defer, reason, "receipt-admission", "next-eligible-selection");

    [Fact]
    public void PassDecisionAppliesOncePerPassAndReplays()
    {
        var first = Deferred();
        var applied = Apply(new(Stage.Passed, Receipt), new PassDecided(first, false), Start);
        Assert.Equal(Result.Applied, applied.Result);
        Assert.Equal(first, applied.State.Wait!.LastDecision);
        Assert.Equal(first.Pass, Assert.Single(applied.State.Wait.CountedPasses!));
        var replay = Apply(applied.State, new PassDecided(first with { Reason = "changed" }, false), Start);
        Assert.Equal(Result.Replay, replay.Result);
        Assert.Equal(applied.State, replay.State);
        var later = Apply(applied.State, new PassDecided(Deferred(), false), Start);
        Assert.Equal(later.State, Apply(later.State, new PassDecided(first, false), Start).State);
    }

    [Fact]
    public void SuppressedPassDecisionNeverCountsTowardUnusedExpiry()
    {
        var state = new State(Stage.Passed, Receipt);
        var drain = Deferred() with { Kind = DecisionKind.Suppressed };
        for (var tick = 0; tick < UnusedPassedTickLimit; tick++)
        {
            state = Apply(state, new PassDecided(drain, false), Start).State;
            Assert.Equal(drain, state.Wait!.LastDecision);
            Assert.Empty(state.Wait.CountedPasses ?? []);
            Assert.Equal(Stage.Passed, state.Stage);
            drain = drain with { Pass = Guid.NewGuid() };
        }
        var first = state.Wait!.DecidedPasses![0];
        Assert.Equal(Result.Replay, Apply(state, new PassDecided(Deferred() with { Pass = first }, false), Start).Result);
    }

    [Fact]
    public void TenthQualifyingPassDecisionInvalidatesWithThatDecision()
    {
        var state = new State(Stage.Passed, Receipt);
        for (var tick = 1; tick < UnusedPassedTickLimit; tick++)
            state = Apply(state, new PassDecided(Deferred(), false), Start).State;
        var final = Deferred("MemberDecidedThisTick member=54d11b73");
        var expired = Apply(state, new PassDecided(final, false), Start);
        Assert.Equal(Stage.Invalidated, expired.State.Stage);
        Assert.Equal(MergeTrainInvalidationReason.UnusedPassedExpired, expired.Invalidation);
        Assert.Equal(final, expired.State.Wait!.LastDecision);
        Assert.Contains(final.Reason, expired.Reason, StringComparison.Ordinal);
        Assert.Equal(Result.Replay, Apply(expired.State, new PassDecided(final, false), Start).Result);
    }

    [Fact]
    public void PassDecisionPreservesMemberWaitAndGuardExits()
    {
        var held = Apply(new(Stage.Passed, Receipt), new MemberHoldStarted(), Start).State;
        var drain = Deferred() with { Kind = DecisionKind.Suppressed };
        var expired = Apply(held, new PassDecided(drain, true), Start.AddMinutes(30));
        Assert.Equal(MergeTrainInvalidationReason.MemberWaitExpired, expired.Invalidation);
        Assert.Equal("Member wait deadline expired.", expired.Reason);
        Assert.Equal(drain, expired.State.Wait!.LastDecision);
        var guarded = Apply(expired.State, new GuardAdded(), Start).State;
        Assert.Equal(Start, Apply(guarded, new GuardRead(), Start.AddDays(7).AddTicks(-1)).State.GuardSince);
        var retired = Apply(guarded, new GuardRead(), Start.AddDays(7)).State;
        Assert.Null(retired.GuardSince);
        Assert.Equal(drain, retired.Wait!.LastDecision);
    }

    [Fact]
    public void InfrastructureFailureReceiptRoundTripsAttributionAndLegacyPayloadStillReads()
    {
        var directory = SharedTestSupport.CreateTempDirectory();
        try
        {
            const string code = AcceptanceCohortInfrastructureReasonCodes.TrxEvidenceIncoherent;
            const string detail = "retained.trx has incoherent TRX evidence.";
            var database = Path.Combine(directory, "train.db");
            var store = new MergeTrainAcceptanceStore(database, new ModelClock());
            var input = CreateReleaseReceipt(directory) with
            {
                Outcome = MergeTrainGateOutcome.InfrastructureFailure,
                ValidForLanding = false,
                GateTestResultPaths = [],
                InfrastructureReasonCode = code,
                InfrastructureDetail = detail
            };
            store.SaveGateReceipt(input);

            var reopened = new MergeTrainAcceptanceStore(database, new ModelClock());
            var reread = Assert.IsType<MergeTrainReceipt>(reopened.TryReadReceipt(input.Identity.Value));
            Assert.Equal(MergeTrainGateOutcome.InfrastructureFailure, reread.Outcome);
            Assert.Equal(code, reread.InfrastructureReasonCode);
            Assert.Equal(detail, reread.InfrastructureDetail);

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.Parameters.AddWithValue("$train", input.Identity.Value);
            command.CommandText = "SELECT payload_json FROM merge_train_receipts WHERE train_id=$train;";
            using var payload = JsonDocument.Parse(Assert.IsType<string>(command.ExecuteScalar()));
            Assert.Equal(code, payload.RootElement.GetProperty("infrastructureReasonCode").GetString());
            Assert.Equal(detail, payload.RootElement.GetProperty("infrastructureDetail").GetString());

            command.CommandText = """
                UPDATE merge_train_receipts
                SET payload_json=json_remove(payload_json, '$.infrastructureReasonCode', '$.infrastructureDetail')
                WHERE train_id=$train;
                """;
            Assert.Equal(1, command.ExecuteNonQuery());
            var legacy = Assert.IsType<MergeTrainReceipt>(reopened.TryReadReceipt(input.Identity.Value));
            Assert.Equal(MergeTrainGateOutcome.InfrastructureFailure, legacy.Outcome);
            Assert.Null(legacy.InfrastructureReasonCode);
            Assert.Null(legacy.InfrastructureDetail);
        }
        finally { SharedTestSupport.RemoveTempDirectory(directory); }
    }

    [Theory]
    [InlineData(MergeTrainGateOutcome.Passed)]
    [InlineData(MergeTrainGateOutcome.InfrastructureFailure)]
    public void SaveGateReceipt_NormalizesAttributionForFinalOutcome(MergeTrainGateOutcome outcome)
    {
        var directory = SharedTestSupport.CreateTempDirectory();
        try
        {
            var store = new MergeTrainAcceptanceStore(Path.Combine(directory, "train.db"), new ModelClock());
            var passing = CreateReleaseReceipt(directory);
            var receipt = outcome == MergeTrainGateOutcome.Passed
                ? passing with { InfrastructureReasonCode = "prior-failure", InfrastructureDetail = "Prior attempt." }
                : passing with
                {
                    Outcome = outcome, ValidForLanding = false, GateTestResultPaths = [],
                    FailedChecks = ["missing-tools\r\n" + new string('x', 1000)]
                };
            var saved = store.SaveGateReceipt(receipt);
            Assert.Equal(outcome, saved.Outcome);
            var reread = Assert.IsType<MergeTrainReceipt>(store.TryReadReceipt(receipt.Identity.Value));
            if (outcome == MergeTrainGateOutcome.Passed)
            {
                Assert.True(reread.HasAuthoritativeLandingEvidence);
                Assert.Null(reread.InfrastructureReasonCode);
                Assert.Null(reread.InfrastructureDetail);
                return;
            }

            Assert.Equal("infrastructure-failure-unspecified", reread.InfrastructureReasonCode);
            var detail = Assert.IsType<string>(reread.InfrastructureDetail);
            Assert.Contains("missing-tools", detail);
            Assert.Equal(256, detail.Length);
            Assert.DoesNotContain('\r', detail);
            Assert.DoesNotContain('\n', detail);
        }
        finally { SharedTestSupport.RemoveTempDirectory(directory); }
    }

    [Fact]
    public void EveryDocumentedNonTerminalStateHasBoundedExits()
    {
        var doc = ReadM1();
        var states = Regex.Match(doc, @"\*\*States\.\*\* (.+)").Groups[1].Value;
        var nonTerminal = ReadStates(states, "are non-terminal");
        var terminal = ReadStates(states, "are terminal");
        var cases = new Dictionary<Stage, Action>
        {
            [Stage.Passed] = () => Passed(doc),
            [Stage.MemberHeld] = () => MemberHeld(doc),
            [Stage.Released] = () => Released(doc),
            [Stage.Prepared] = () => Prepared(doc)
        };
        Assert.Equal(nonTerminal.Order(), cases.Keys.Order());
        Assert.Equal(Enum.GetValues<Stage>().Order(), terminal.Concat(nonTerminal).Append(Stage.Absent).Order());
        foreach (var checkExit in cases.Values)
            checkExit();
    }

    [Fact]
    public void DocumentedGuardsExpireWithoutChangingTerminalDisposition()
    {
        var doc = ReadM1();
        foreach (var guard in new[] { "Suppressed pair", "Implicated binding" })
        {
            var days = Bound(doc, guard, "days");
            Assert.Equal(TimeSpan.FromDays(days), GuardExpiry);
            foreach (var terminal in new[] { Stage.Finalized, Stage.Invalidated })
            {
                var original = new State(terminal, Receipt);
                var added = Apply(original, new GuardAdded(), Start);
                Assert.Equal(Start, added.State.GuardSince);
                var before = Start.AddDays(days).AddTicks(-1);
                Assert.Equal(added.State, Apply(added.State, new GuardAdded(), before).State);
                Assert.Equal(added.State, Apply(added.State, new GuardRead(), before).State);
                var moved = Apply(added.State, new GuardRead(BindingChanged: true), before);
                Assert.Equal(original, moved.State);
                var expired = Apply(added.State, new GuardRead(), Start.AddDays(days));
                Assert.Equal(Result.Applied, expired.Result);
                Assert.Equal("Admission guard retired.", expired.Reason);
                Assert.Equal(original, expired.State);
                Assert.False(expired.LandingEligible);
                Assert.Equal(Result.Replay, Apply(expired.State, new GuardRead(), Start.AddDays(days + 1)).Result);
            }
        }
    }

    [Fact]
    public void ImplicationExcludesExactRevisionAcrossMainAdvanceUntilOriginalDeadline()
    {
        var days = Bound(ReadM1(), "Implicated binding", "days");
        var directory = SharedTestSupport.CreateTempDirectory();
        try
        {
            var database = Path.Combine(directory, "train.db");
            var clock = new ModelClock();
            var firstMain = new string('c', 40);
            var secondMain = new string('d', 40);
            var candidate = ImplicationCandidate('a', 'b', secondMain);
            var revised = ImplicationCandidate('a', 'e', secondMain);
            var partner = ImplicationCandidate('f', 'f', secondMain);
            var revision = new string('b', 40);
            var key = ConductorAcceptanceCohortAttributedMembers.Key(candidate.GoalId, revision);
            var store = new MergeTrainAcceptanceStore(database, clock);
            store.RecordTrainImplicatedCandidate(candidate.GoalId, revision, "original", firstMain);

            var deadline = Start.AddDays(days);
            clock.Now = deadline.AddTicks(-1);
            Assert.Equal(key, Assert.Single(store.ReadTrainImplicatedCandidateKeys()));
            store.RecordTrainImplicatedCandidate(candidate.GoalId, revision, "replay-after-advance", secondMain);
            var reopened = new MergeTrainAcceptanceStore(database, clock);
            var keys = reopened.ReadTrainImplicatedCandidateKeys();
            Assert.Equal(key, Assert.Single(keys));
            Assert.Null(ConductorMergeTrainSelector.Select([candidate, partner], trainImplicatedMemberKeys: keys));
            Assert.NotNull(ConductorMergeTrainSelector.Select([revised, partner], trainImplicatedMemberKeys: keys));

            clock.Now = deadline;
            keys = reopened.ReadTrainImplicatedCandidateKeys();
            Assert.Empty(keys);
            Assert.NotNull(ConductorMergeTrainSelector.Select([candidate, partner], trainImplicatedMemberKeys: keys));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(directory);
        }
    }

    private static ConductorSpeculativeAcceptanceCandidate ImplicationCandidate(char goal, char revision, string main)
    {
        var id = new GoalId(new string(goal, 32));
        var projection = new GateReadyCandidateProjection(id, GoalLifecycleState.Verified,
            GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
            [$"src/Member{goal}.cs"], [$"member:{goal}"],
            new GateReadyMergeEvidence(new string(revision, 40), main,
                GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected));
        return new(id, new GateReadyCandidateProjectionResult.Ready(projection));
    }

    private static void Passed(string doc)
    {
        var limit = Bound(doc, "No intent and no active M1 or M4 hold", "owning ticks");
        Assert.Equal(UnusedPassedTickLimit, limit);
        var state = Apply(new(Stage.Absent), new Save(Receipt, true, true), Start).State;
        AssertExit(Apply(state, new Prepare(Receipt, Landing, true), Start), Stage.Prepared, "Landing prepared.");
        for (var tick = 1; tick <= limit; tick++)
        {
            var observation = new WaitTick(new Guid(tick, 0, 0, new byte[8]), ActiveHold: false);
            Assert.Equal(state, Apply(state, observation with { ActiveHold = true }, Start).State);
            var next = Apply(state, observation, Start);
            if (tick < limit)
            {
                Assert.Equal(Stage.Passed, next.State.Stage);
                Assert.Equal(tick, next.State.Wait!.CountedPasses!.Count);
                Assert.Equal(next.State, Apply(next.State, observation, Start).State);
            }
            else
            {
                AssertExit(next, Stage.Invalidated, "Unused passed receipt tick limit reached.");
                Assert.False(next.LandingEligible);
            }
            state = next.State;
        }
    }

    private static void MemberHeld(string doc)
    {
        var limit = Bound(doc, "observation limit reached", "qualifying observation ticks");
        var minutes = Bound(doc, "First member wait reaches", "minutes");
        Assert.Equal(HoldTickLimit, limit);
        Assert.Equal(MemberWaitBudget, TimeSpan.FromMinutes(minutes));
        var state = new State(Stage.Passed, Receipt);
        var first = Apply(state, new Observe(true, false), Start);
        var nextPass = Apply(first.State, new BeginPass(), Start).State;
        AssertExit(Apply(nextPass, new EndPass(), Start), Stage.Passed, "Member hold no longer observed.");
        AssertExit(Apply(first.State, new Prepare(Receipt, Landing, true), Start), Stage.Prepared, "Landing prepared.");
        for (var tick = 1; tick <= limit; tick++)
        {
            var observed = Apply(state, new Observe(true, false), Start);
            Assert.Equal(observed.State, Apply(observed.State, new Observe(true, false), Start).State);
            if (tick < limit) Assert.Equal(tick, observed.State.HeldTicks);
            else AssertExit(observed, Stage.Released, "hold-limit");
            state = Apply(observed.State, new BeginPass(), Start).State;
        }
        var persisted = Apply(new(Stage.Passed, Receipt), new MemberHoldStarted(), Start).State;
        var deadline = Start.AddMinutes(minutes);
        Assert.Equal(persisted, Apply(persisted, new MemberHoldStarted(), deadline.AddTicks(-1)).State);
        var expired = Apply(persisted, new Prepare(Receipt, Landing, true), deadline);
        AssertExit(expired, Stage.Invalidated, "Member wait deadline expired.");
        Assert.False(expired.LandingEligible);
    }

    [Fact]
    public void MovedBindingKeepsPassedReceiptUntilUnusedDeadline()
    {
        var limit = Bound(ReadM1(), "No intent and no active M1 or M4 hold", "owning ticks");
        var directory = SharedTestSupport.CreateTempDirectory();
        try
        {
            var clock = new ModelClock();
            var store = new MergeTrainAcceptanceStore(Path.Combine(directory, "train.db"), clock);
            var receipt = store.SaveGateReceipt(CreateReleaseReceipt(directory));
            var members = receipt.Identity.Members;
            var moved = new PassedMergeTrainReceiptHolds.Observation(
                new string('f', 40),
                members.ToDictionary(member => member.GoalId, member => (string?)member.CandidateRevision),
                new HashSet<GoalId> { members[0].GoalId }, "integration");
            var holds = new PassedMergeTrainReceiptHolds(clock.GetUtcNow);
            var reported = new HashSet<string>();

            holds.BeginPass();
            Assert.False(holds.Observe(receipt, moved, store).Released);
            Assert.Empty(holds.HeldGoalIds);
            Assert.True(holds.ReportStaleOnce(reported, receipt));
            for (var tick = 1; tick < limit; tick++)
            {
                holds.EndPass();
                holds.Reconcile(store, [], reported);
                Assert.Null(store.TryReadInvalidation(receipt.Identity.Value));
                Assert.Equal(receipt.ReceiptId, Assert.Single(store.ReadPassedReceiptsForGoal(members[0].GoalId)).ReceiptId);
                Assert.False(holds.ReportStaleOnce(reported, receipt));
                holds.BeginPass();
            }

            holds.EndPass();
            holds.Reconcile(store, [], reported);
            Assert.Empty(reported);
            Assert.Equal(MergeTrainInvalidationReason.UnusedPassedExpired,
                store.TryReadInvalidation(receipt.Identity.Value)?.Reason);
            Assert.Empty(store.ReadReplayCandidatesForGoal(members[0].GoalId));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(directory);
        }
    }

    [Fact]
    public void PreparedReceiptWithMovedMainReportsStaleOnceUntilFinalized()
    {
        var directory = SharedTestSupport.CreateTempDirectory();
        try
        {
            var clock = new ModelClock();
            var store = new MergeTrainAcceptanceStore(Path.Combine(directory, "train.db"), clock);
            var receipt = store.SaveGateReceipt(CreateReleaseReceipt(directory));
            var train = receipt.Identity.Value;
            store.PrepareLanding(receipt, new string('e', 40), receipt.Identity.ObservedMainRevision);
            var holds = new PassedMergeTrainReceiptHolds(clock.GetUtcNow);
            var reported = new HashSet<string>();
            var movedMain = new string('f', 40);
            var candidates = new[] { ImplicationCandidate('a', 'a', movedMain), ImplicationCandidate('b', 'b', movedMain) };
            var staleObservations = 0;
            var staleReports = 0;

            for (var pass = 1; pass <= 3; pass++)
            {
                holds.BeginPass();
                Assert.Empty(PassedMergeTrainReceiptSelector.Find(candidates, new HashSet<string>(),
                    (stale, moved) =>
                    {
                        Assert.Equal(receipt.ReceiptId, stale.ReceiptId);
                        Assert.Equal("integration", moved);
                        staleObservations++;
                        if (holds.ReportStaleOnce(reported, stale))
                            staleReports++;
                    },
                    null, null, null, _ => throw new InvalidOperationException("Ready candidate heads are supplied."),
                    null, store.ReadReplayCandidatesForGoal, () => new HashSet<string>(), (_, _) => true, "integration"));
                Assert.Equal(pass, staleObservations);
                Assert.Equal(1, staleReports);
                holds.EndPass();
                holds.Reconcile(store, [], reported);
            }

            store.CompleteLandingEffects(train, receipt.ReceiptId);
            holds.BeginPass();
            holds.EndPass();
            holds.Reconcile(store, [], reported);
            Assert.Empty(store.ReadReplayCandidatesForGoal(candidates[0].GoalId));
            Assert.Empty(reported);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(directory);
        }
    }

    private static void Released(string doc)
    {
        Assert.Equal(1, Bound(doc, "Member hold released", "owning tick"));
        var holdTicks = Bound(doc, "observation limit reached", "qualifying observation ticks");
        var localRelease = Apply(new(Stage.Passed, Receipt), new Observe(true, true), Start);
        AssertExit(localRelease, Stage.Released, "landing-held");
        AssertExit(Apply(localRelease.State, new Restart(), Start), Stage.Absent, "Local receipt tracking cleared.");
        AssertExit(Apply(localRelease.State, new Retire(), Start), Stage.Absent, "Local receipt tracking cleared.");

        var directory = SharedTestSupport.CreateTempDirectory();
        try
        {
            var receipt = CreateReleaseReceipt(directory);
            // Evidence is stored beside the database, so each scenario needs its own directory.
            AssertDurableRelease(Path.Combine(directory, "operator", "train.db"), receipt, releaseTick: 1, operatorHold: true);
            AssertDurableRelease(Path.Combine(directory, "tick-limit", "train.db"), receipt, holdTicks, operatorHold: false);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(directory);
        }
    }

    private static void AssertDurableRelease(string database, MergeTrainReceipt receipt, int releaseTick, bool operatorHold)
    {
        var clock = new ModelClock();
        var store = new MergeTrainAcceptanceStore(database, clock);
        receipt = store.SaveGateReceipt(receipt);
        Assert.True(receipt.HasAuthoritativeLandingEvidence);
        var train = receipt.Identity.Value;
        var members = receipt.Identity.Members;
        var blocked = members[0].GoalId;
        var operatorRequests = new Dictionary<GoalId, string> { [blocked] = "hold-request" };
        var observation = new PassedMergeTrainReceiptHolds.Observation(
            receipt.Identity.ObservedMainRevision,
            members.ToDictionary(member => member.GoalId, member => (string?)member.CandidateRevision),
            new HashSet<GoalId> { blocked }, "integration",
            LandingHeldRequestIds: operatorHold ? operatorRequests : null);
        var holds = new PassedMergeTrainReceiptHolds(clock.GetUtcNow);
        for (var tick = 1; tick < releaseTick; tick++)
        {
            clock.Now = Start.AddSeconds(tick);
            holds.BeginPass();
            var held = holds.Observe(receipt, observation, store);
            Assert.False(held.Released);
            Assert.Equal(tick, held.HeldTicks);
            holds.EndPass();
            Assert.NotNull(store.TryReadReceipt(train));
            Assert.Null(store.TryReadInvalidation(train));
        }

        clock.Now = Start.AddSeconds(releaseTick);
        holds.BeginPass();
        var released = holds.Observe(receipt, observation, store);
        Assert.True(released.Released);
        Assert.Equal(operatorHold ? "landing-held" : null, released.ReleaseReason);
        Assert.Empty(holds.HeldGoalIds);
        Assert.False(holds.Observe(receipt, observation, store).Released);
        holds.EndPass();

        // Reopen before the next pass so the assertion depends on the release tick's durable write.
        var reopened = new MergeTrainAcceptanceStore(database, clock);
        Assert.Null(reopened.TryReadReceipt(train));
        var invalidation = Assert.IsType<MergeTrainReceiptInvalidation>(reopened.TryReadInvalidation(train));
        Assert.Equal(receipt.ReceiptId, invalidation.ReceiptId);
        Assert.Equal(MergeTrainInvalidationReason.HoldReleased, invalidation.Reason);
        Assert.Equal("Member hold released.", invalidation.Detail);
        Assert.Equal(clock.Now, invalidation.InvalidatedAt);

        clock.Now = clock.Now.AddSeconds(1);
        var restarted = new PassedMergeTrainReceiptHolds(clock.GetUtcNow);
        Assert.Empty(restarted.HeldGoalIds);
        restarted.BeginPass();
        // Force delivery of a release against the same generation even though lookup now omits it.
        Assert.True(restarted.Observe(receipt, observation with { LandingHeldRequestIds = operatorRequests }, reopened).Released);
        restarted.EndPass();
        Assert.Equal(invalidation, reopened.TryReadInvalidation(train));
        Assert.Null(reopened.TryReadReceipt(train));
        Assert.Throws<InvalidOperationException>(() => reopened.PrepareLanding(
            receipt, members[0].CandidateRevision, receipt.Identity.ObservedMainRevision));
    }

    private static MergeTrainReceipt CreateReleaseReceipt(string directory)
    {
        var trx = Path.Combine(directory, "release-gate.trx");
        File.WriteAllText(trx, """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results><UnitTestResult testName="ReleaseGate" outcome="Passed" /></Results>
              <ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
            </TestRun>
            """);
        var identity = MergeTrainIdentity.Create([ReleaseMember('a'), ReleaseMember('b')], new string('d', 40),
            new string('e', 40), "manifest");
        return new("merge-train-receipt-" + identity.Value, identity, MergeTrainGateOutcome.Passed,
            Start, 1, [], 0, [trx], ValidForLanding: true);
    }

    private static MergeTrainMemberBinding ReleaseMember(char id)
    {
        var revision = new string(id, 40);
        return new(new GoalId(new string(id, 32)), revision, revision, ["src/Build.cs"], [],
            ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto, "Clean", "NoConflictsDetected", revision);
    }

    private sealed class ModelClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void Prepared(string doc)
    {
        var minutes = Bound(doc, "Recovery deadline reached without", "minutes");
        Assert.Equal(minutes, Bound(doc, "Recovery deadline reached and", "minutes"));
        Assert.Equal(PreparedRecoveryBudget, TimeSpan.FromMinutes(minutes));
        var prepared = Apply(new(Stage.Passed, Receipt), new Prepare(Receipt, Landing, true), Start).State;
        var confirmed = Apply(prepared, new Recover(true, false), Start);
        Assert.True(confirmed.RecoveryConfirmed);
        AssertExit(Apply(confirmed.State, new EffectsApplied(Receipt.ReceiptId), Start), Stage.Finalized, "Landing effects applied.");
        var before = Start.AddMinutes(minutes).AddTicks(-1);
        Assert.Equal(prepared, Apply(prepared, new Prepare(Receipt, Landing with { PreparedAt = before }, true), before).State);
        Assert.Equal(prepared, Apply(prepared, new Recover(false, true), before).State);
        var deadline = Start.AddMinutes(minutes);
        var invalidated = Apply(prepared, new Recover(false, true), deadline);
        AssertExit(invalidated, Stage.Invalidated, "Prepared landing never reached integration.");
        Assert.False(invalidated.LandingEligible);
        Assert.False(invalidated.RecoveryConfirmed);
        Assert.Equal(invalidated.State, Apply(invalidated.State, new Recover(false, true), deadline).State);
        var escalated = Apply(prepared, new Recover(false, false), deadline);
        AssertExit(escalated, Stage.RecoveryEscalated, "Prepared landing recovery could not verify a safe disposition.");
        Assert.False(escalated.LandingEligible);
        Assert.Equal(prepared.Intent, escalated.State.Intent);
        var blocked = Apply(confirmed.State, new RecoveryBlocked("Landing effects unavailable."), deadline);
        AssertExit(blocked, Stage.RecoveryEscalated, "Landing effects unavailable.");
        Assert.False(blocked.LandingEligible);
    }

    private static void AssertExit(Decision decision, Stage stage, string reason)
    {
        Assert.Equal(Result.Applied, decision.Result);
        Assert.Equal(stage, decision.State.Stage);
        Assert.Equal(reason, decision.Reason);
    }

    private static Stage[] ReadStates(string states, string suffix)
    {
        var list = Regex.Match(states, $@"(?:^|\. )(\w+(?:, \w+)*(?: and \w+)?) {suffix}\b");
        Assert.True(list.Success, $"M1 state classification missing: {suffix}");
        return Regex.Split(list.Groups[1].Value, ", | and ").Select(Enum.Parse<Stage>).ToArray();
    }

    private static int Bound(string doc, string row, string unit)
    {
        var columns = Assert.Single(doc.Split('\n').Where(line => line.StartsWith('|')).Select(line => line.Split('|'))
            .Where(fields => fields[1].Trim() == row || fields[2].Contains(row, StringComparison.Ordinal)));
        var bound = Regex.Match(columns[5], $@"\b(\d+) {Regex.Escape(unit)}\b");
        Assert.True(bound.Success, $"M1 bound missing: {row}");
        return int.Parse(bound.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static string ReadM1()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var start = doc.IndexOf("## M1.", StringComparison.Ordinal);
        var end = doc.IndexOf("## M2.", start, StringComparison.Ordinal);
        var m1 = doc[start..end];
        Assert.DoesNotContain("Proposed", m1, StringComparison.OrdinalIgnoreCase);
        Assert.All(m1.Split('\n').Where(line => line.StartsWith('|')).Skip(2),
            row => Assert.Contains("| `MergeTrainReceiptTransitions.Apply` |", row, StringComparison.Ordinal));
        return m1;
    }
}
