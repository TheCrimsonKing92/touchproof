using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class MergeTrainReceiptTransitions
{
    internal const int HoldTickLimit = 10;
    internal const int UnusedPassedTickLimit = 10;
    internal static readonly TimeSpan MemberWaitBudget = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan PreparedRecoveryBudget = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan GuardExpiry = TimeSpan.FromDays(7);

    internal enum Stage { Absent, Passed, MemberHeld, Released, Prepared, Finalized, Invalidated, RecoveryEscalated, NonLandingOutcome }
    internal enum Result { Applied, Replay, Rejected }
    internal sealed record Generation(string ReceiptId, DateTimeOffset CompletedAt);
    internal sealed record Intent(string Commit, string? Prior, DateTimeOffset PreparedAt);
    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<DecisionKind>))]
    internal enum DecisionKind { LandNow, Defer, Retire, Escalate, Suppressed }
    internal sealed record PassDecision(Guid Pass, DecisionKind Kind, string Reason, string Owner, string Wake);
    internal sealed record Wait(DateTimeOffset? FirstHeldAt = null, IReadOnlyList<Guid>? CountedPasses = null,
        PassDecision? LastDecision = null, IReadOnlyList<Guid>? DecidedPasses = null);
    internal sealed record State(Stage Stage, Generation? Generation = null, Intent? Intent = null,
        Wait? Wait = null, int HeldTicks = 0, bool Observed = false, bool StaleReported = false,
        DateTimeOffset? GuardSince = null);
    internal sealed record Decision(Result Result, State State, string Reason, bool LandingEligible = false,
        MergeTrainInvalidationReason? Invalidation = null, bool RecoveryConfirmed = false);

    internal abstract record Event;
    internal sealed record Save(Generation Generation, bool Authoritative, bool GateRecorded) : Event;
    internal sealed record Prepare(Generation Generation, Intent Intent, bool Authoritative) : Event;
    internal sealed record UsePreparedIntent(Generation Generation, string Commit, string? Prior, bool Authoritative) : Event;
    internal sealed record EffectsApplied(string ReceiptId) : Event;
    internal sealed record Recover(bool Reachable, bool SafeToAbandon) : Event;
    internal sealed record RecoveryBlocked(string Detail) : Event;
    internal sealed record Invalidate(MergeTrainInvalidationReason Reason, string Detail) : Event;
    internal sealed record Observe(bool KnownBinding, bool OperatorHold) : Event;
    internal sealed record BeginPass : Event;
    internal sealed record EndPass : Event;
    internal sealed record Retire : Event;
    internal sealed record ReportStale : Event;
    internal sealed record Restart : Event;
    internal sealed record WaitTick(Guid Pass, bool ActiveHold) : Event;
    internal sealed record PassDecided(PassDecision Decision, bool ActiveHold, bool InitializeOnly = false) : Event;
    internal sealed record MemberHoldStarted : Event;
    internal sealed record GuardAdded : Event;
    internal sealed record GuardRead(bool BindingChanged = false) : Event;

    internal static Decision Apply(State state, Event change, DateTimeOffset now)
    {
        Decision Applied(State next, string reason, bool eligible = false) => new(Result.Applied, next, reason, eligible);
        Decision Replay(string reason) => new(Result.Replay, state, reason);
        Decision Reject(string reason) => new(Result.Rejected, state, reason);
        Decision InvalidateWith(MergeTrainInvalidationReason reason, string detail) =>
            new(Result.Applied, state with { Stage = Stage.Invalidated, HeldTicks = 0 }, detail, Invalidation: reason);
        var wait = state.Wait ?? new();
        var admissionRecorded = false;

        if (change is PassDecided admission)
        {
            if (state.Stage == Stage.Absent) return Reject("Admission requires a receipt.");
            var decision = admission.Decision;
            if (wait.LastDecision?.Pass == decision.Pass || wait.DecidedPasses?.Contains(decision.Pass) == true ||
                wait.CountedPasses?.Contains(decision.Pass) == true)
                return Replay("Receipt pass already recorded.");

            // Legacy initialization has no historical pass identity. Only owning passes enter the replay ledger.
            var last = admission.InitializeOnly && wait.LastDecision is not null ? wait.LastDecision : decision;
            wait = wait with
            {
                LastDecision = last,
                DecidedPasses = admission.InitializeOnly ? wait.DecidedPasses : [.. wait.DecidedPasses ?? [], decision.Pass]
            };
            state = state with { Wait = wait };
            admissionRecorded = true;
            if (state.Stage is not (Stage.Passed or Stage.MemberHeld))
                return Applied(state, "Receipt disposition recorded.");

            // Reuse both deadlines, including the member deadline while admission is suppressed.
            change = new WaitTick(decision.Pass, admission.ActiveHold || decision.Kind == DecisionKind.Suppressed);
        }

        // Check elapsed member time before preparation or another wait observation can use the binding.
        if ((change is WaitTick or MemberHoldStarted || change is Prepare { Authoritative: true } prepareEvent &&
             prepareEvent.Generation == state.Generation) &&
            (state.Stage is Stage.Passed or Stage.MemberHeld) &&
            wait.FirstHeldAt is { } firstHeld && now - firstHeld >= MemberWaitBudget)
        {
            return InvalidateWith(MergeTrainInvalidationReason.MemberWaitExpired, "Member wait deadline expired.");
        }

        switch (change)
        {
            case Save recorded:
                if (state.Stage == Stage.Invalidated &&
                    (state.Generation is not { } previous || recorded.Generation.CompletedAt <= previous.CompletedAt ||
                     state.Intent is not null || !recorded.GateRecorded))
                    return Reject("An invalidated merge train receipt requires a fresh gate completion.");
                if (state.Stage is not Stage.Absent and not Stage.Invalidated)
                    return Replay("The train already has a receipt.");
                return Applied(new(recorded.Authoritative ? Stage.Passed : Stage.NonLandingOutcome, recorded.Generation),
                    "Gate receipt recorded.");
            case Prepare prepare:
                if (!prepare.Authoritative || prepare.Generation != state.Generation)
                    return Reject("Merge train landing requires its exact authoritative receipt generation.");
                if (state.Stage == Stage.Prepared)
                {
                    return state.Intent is { } intent && intent.Commit == prepare.Intent.Commit &&
                        intent.Prior == prepare.Intent.Prior
                        ? Replay("Landing preparation already recorded.")
                        : Reject("Merge train landing preparation conflicts with the recorded intent.");
                }
                return state.Stage is Stage.Passed or Stage.MemberHeld
                    ? Applied(state with { Stage = Stage.Prepared, Intent = prepare.Intent, HeldTicks = 0 },
                        "Landing prepared.", eligible: true)
                    : Reject("Merge train binding cannot be prepared for landing in its current state.");
            case EffectsApplied effects when effects.ReceiptId == state.Generation?.ReceiptId:
                return state.Stage switch
                {
                    Stage.Prepared => Applied(state with { Stage = Stage.Finalized }, "Landing effects applied."),
                    Stage.Finalized => Replay("Landing effects already applied."),
                    _ => Reject("Merge train landing effects were not finalized exactly once.")
                };
            case UsePreparedIntent { Authoritative: true } use when state is { Stage: Stage.Prepared, Intent: { } intent } &&
                use.Generation == state.Generation && use.Commit == intent.Commit && use.Prior == intent.Prior:
                return now - intent.PreparedAt < PreparedRecoveryBudget
                    ? new(Result.Replay, state, "Prepared intent confirmed for ref update.", LandingEligible: true)
                    : Reject("Prepared landing recovery deadline elapsed.");
            case Recover recovery when state is { Stage: Stage.Prepared, Intent: { } prepared }:
                if (recovery.Reachable)
                    return new(Result.Replay, state, "Reachable integration commit confirmed.", RecoveryConfirmed: true);
                if (now - prepared.PreparedAt < PreparedRecoveryBudget)
                    return Replay("Prepared recovery deadline has not elapsed.");
                if (recovery.SafeToAbandon)
                    return new(Result.Applied, state with { Stage = Stage.Invalidated, Intent = null },
                        "Prepared landing never reached integration.", Invalidation: MergeTrainInvalidationReason.PreparedRecoveryExpired);
                return Applied(state with { Stage = Stage.RecoveryEscalated }, "Prepared landing recovery could not verify a safe disposition.");
            case RecoveryBlocked blocked when state is { Stage: Stage.Prepared, Intent: { } pending }:
                return now - pending.PreparedAt < PreparedRecoveryBudget
                    ? Replay("Prepared recovery deadline has not elapsed.")
                    : Applied(state with { Stage = Stage.RecoveryEscalated }, blocked.Detail);
            case Invalidate when state.Stage == Stage.Invalidated:
                return Replay("Binding already invalidated.");
            case Invalidate invalidation when state.Stage is Stage.Passed or Stage.MemberHeld or Stage.Released:
                return InvalidateWith(invalidation.Reason, invalidation.Detail);
            case BeginPass:
                return state.Observed ? Applied(state with { Observed = false }, "Next pass started.") : Replay("Pass already clear.");
            case EndPass when state is { Stage: Stage.MemberHeld, Observed: false }:
                return Applied(state with { Stage = Stage.Passed, HeldTicks = 0 }, "Member hold no longer observed.");
            case EndPass:
                return Replay("No unobserved member hold.");
            case Retire or Restart when state.Stage is Stage.Finalized or Stage.Invalidated or
                Stage.Prepared or Stage.RecoveryEscalated or Stage.NonLandingOutcome:
                return Applied(state with { HeldTicks = 0, Observed = false, StaleReported = false }, "Local receipt tracking cleared.");
            case Retire or Restart:
                return Applied(new(Stage.Absent), "Local receipt tracking cleared.");
            case ReportStale:
                return state.StaleReported ? Replay("Stale binding already reported.")
                    : Applied(state with { StaleReported = true }, "Stale binding reported.");
            case Observe when state.Observed:
                return Replay("Receipt already observed this pass.");
            case Observe observation when state.Stage is Stage.Passed or Stage.MemberHeld or Stage.Released:
                var observed = state with { Observed = true };
                if (!observation.KnownBinding)
                    return Applied(observed with { HeldTicks = 0, Stage = state.Stage == Stage.MemberHeld ? Stage.Passed : state.Stage },
                        "Member binding changed or is unknown.");
                if (state.Stage == Stage.Released)
                    return Applied(observed, "Member hold already released.");
                if (observation.OperatorHold || state.HeldTicks + 1 >= HoldTickLimit)
                    return Applied(observed with { Stage = Stage.Released, HeldTicks = 0 },
                        observation.OperatorHold ? "landing-held" : "hold-limit");
                return Applied(observed with { Stage = Stage.MemberHeld, HeldTicks = state.HeldTicks + 1 }, "Member held.");
            case MemberHoldStarted when state.Stage is Stage.Passed or Stage.MemberHeld:
                return wait.FirstHeldAt is null
                    ? Applied(state with { Wait = wait with { FirstHeldAt = now } }, "Member wait started.")
                    : Replay("Member wait already started.");
            case WaitTick tick when state.Stage is Stage.Passed or Stage.MemberHeld:
                var passes = wait.CountedPasses ?? [];
                if (tick.ActiveHold || passes.Contains(tick.Pass))
                    return admissionRecorded
                        ? Applied(state, "Receipt disposition recorded.")
                        : Replay("Receipt held or pass already counted.");
                if (passes.Count + 1 >= UnusedPassedTickLimit)
                {
                    var detail = "Unused passed receipt tick limit reached.";
                    if (wait.LastDecision is { } latest)
                        detail += $" lastDecision={latest.Kind} reason={latest.Reason} owner={latest.Owner} wake={latest.Wake}";
                    return InvalidateWith(MergeTrainInvalidationReason.UnusedPassedExpired, detail);
                }
                return Applied(state with { Wait = wait with { CountedPasses = [.. passes, tick.Pass] } },
                    "Unused passed receipt tick counted.");
            case GuardAdded:
                return state.GuardSince is null
                    ? Applied(state with { GuardSince = now }, "Admission guard recorded.")
                    : Replay("Admission guard already recorded.");
            case GuardRead guard:
                return state.GuardSince is { } since && (guard.BindingChanged || now - since >= GuardExpiry)
                    ? Applied(state with { GuardSince = null }, "Admission guard retired.")
                    : Replay("Admission guard unchanged.");
            default:
                return Reject("Event is invalid for the current merge train binding.");
        }
    }

    internal sealed class HoldLedger
    {
        private readonly Dictionary<Generation, (State State, IReadOnlyList<GoalId> Members)> _receiptHoldStates = new();

        internal IEnumerable<GoalId> HeldGoalIds => _receiptHoldStates.Values
            .Where(hold => hold.State.Stage == Stage.MemberHeld).SelectMany(hold => hold.Members);

        internal IEnumerable<Generation> Active => _receiptHoldStates.Values
            .Where(hold => hold.State.Stage == Stage.MemberHeld).Select(hold => hold.State.Generation!);

        internal State Read(Generation generation) => _receiptHoldStates.TryGetValue(generation, out var hold)
            ? hold.State : new(Stage.Passed, generation);

        internal void Update(Generation generation, Decision decision, IReadOnlyList<GoalId> members)
        {
            if (decision.Result != Result.Applied) return;
            if (decision.State.Stage == Stage.Absent)
                _receiptHoldStates.Remove(generation);
            else
                _receiptHoldStates[generation] = (decision.State, members);
        }

        internal void ApplyToAll(Event change, DateTimeOffset now)
        {
            foreach (var (generation, hold) in _receiptHoldStates.ToArray())
            {
                var decision = Apply(hold.State, change, now);
                Update(generation, decision, hold.Members);
                if (decision.State is { Stage: Stage.Passed, Observed: false })
                    Update(generation, Apply(decision.State, new Retire(), now), hold.Members);
            }
        }

        internal void RetireDisposed(Func<Generation, bool> isDisposed, DateTimeOffset now)
        {
            foreach (var (generation, hold) in _receiptHoldStates.ToArray())
            {
                if (isDisposed(generation))
                    Update(generation, Apply(hold.State, new Retire(), now), hold.Members);
            }
        }

        internal static bool ReportStaleOnce(HashSet<string> reported, Generation generation, DateTimeOffset now)
        {
            var key = StaleKey(generation);
            var decision = Apply(new(Stage.Passed, StaleReported: reported.Contains(key)), new ReportStale(), now);
            return decision.Result == Result.Applied && reported.Add(key);
        }

        internal static void RetireStaleReports(HashSet<string> reported, IEnumerable<Generation> replayable,
            DateTimeOffset now)
        {
            if (reported.Count == 0) return;
            var activeKeys = replayable.Select(StaleKey).ToHashSet(StringComparer.Ordinal);
            var decision = Apply(new(Stage.Passed, StaleReported: true), new Retire(), now);
            if (decision.Result == Result.Applied && !decision.State.StaleReported)
                reported.RemoveWhere(key => !activeKeys.Contains(key));
        }

        private static string StaleKey(Generation generation) =>
            $"{generation.ReceiptId}:{generation.CompletedAt.UtcTicks}";
    }

    internal static class Persistence
    {
        internal static int Write(SqliteConnection connection, SqliteTransaction transaction,
            string sql, params (string Name, object? Value)[] parameters)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return command.ExecuteNonQuery();
        }

        // A replacement receipt generation takes the next rowid so lookups can use save order.
        internal static void SaveReceipt(SqliteConnection connection, SqliteTransaction transaction,
            string train, string receipt, string payload) => Write(connection, transaction, """
            INSERT INTO merge_train_receipts(train_id, receipt_id, payload_json)
            VALUES($train, $receipt, $payload)
            ON CONFLICT(train_id) DO UPDATE SET
                receipt_id=excluded.receipt_id,
                payload_json=excluded.payload_json,
                rowid=(SELECT MAX(rowid) FROM merge_train_receipts) + 1;
            """, ("$train", train), ("$receipt", receipt), ("$payload", payload));

        internal static void UpdateReceipt(SqliteConnection connection, SqliteTransaction transaction,
            string train, string payload) => Write(connection, transaction,
            "UPDATE merge_train_receipts SET payload_json=$payload WHERE train_id=$train;",
            ("$train", train), ("$payload", payload));

        internal static void WriteReceiptMembers(SqliteConnection connection, SqliteTransaction transaction,
            string train, IReadOnlyList<MergeTrainMemberBinding> members)
        {
            foreach (var goal in members.Select(member => member?.GoalId?.Value)
                         .Where(goal => !string.IsNullOrWhiteSpace(goal)).Distinct(StringComparer.Ordinal))
                Write(connection, transaction,
                    "INSERT OR IGNORE INTO merge_train_receipt_members(goal_id, train_id) VALUES($goal, $train);",
                    ("$goal", goal), ("$train", train));
        }

        internal static void PrepareLanding(SqliteConnection connection, SqliteTransaction transaction,
            string train, string receipt, Intent intent) => Write(connection, transaction, """
            INSERT INTO merge_train_landings(train_id, receipt_id, commit_revision, prior_integration_revision, state, updated_at)
            VALUES($train, $receipt, $commit, $prior, 'prepared', $updated);
            """, ("$train", train), ("$receipt", receipt), ("$commit", intent.Commit), ("$prior", intent.Prior),
            ("$updated", intent.PreparedAt.ToString("O")));

        internal static int CompleteLanding(SqliteConnection connection, SqliteTransaction transaction,
            string train, string receipt, DateTimeOffset now) => Write(connection, transaction, """
            UPDATE merge_train_landings SET state='finalized', updated_at=$updated
            WHERE train_id=$train AND receipt_id=$receipt AND state='prepared';
            """, ("$train", train), ("$receipt", receipt), ("$updated", now.ToString("O")));

        internal static void RemoveAbandonedIntent(SqliteConnection connection, SqliteTransaction transaction,
            string train, string receipt) => Write(connection, transaction, """
            DELETE FROM merge_train_landings WHERE train_id=$train AND receipt_id=$receipt AND state='prepared';
            """, ("$train", train), ("$receipt", receipt));

        internal static void RecordImplication(SqliteConnection connection, SqliteTransaction transaction,
            GoalId goalId, string candidate, string train, string main, DateTimeOffset now) =>
            Write(connection, transaction, """
                INSERT INTO merge_train_implicated_candidates(goal_id, candidate_revision, train_id, observed_main_revision, recorded_at)
                VALUES($goal, $candidate, $train, $main, $at)
                """, ("$goal", goalId.Value), ("$candidate", candidate), ("$train", train), ("$main", main), ("$at", now.ToString("O")));

        internal static void SuppressPair(SqliteConnection connection, SqliteTransaction transaction,
            string pair, string train, DateTimeOffset now) => Write(connection, transaction, """
            INSERT INTO merge_train_pair_suppressions(pair_fingerprint, train_id, created_at)
            VALUES($pair, $train, $at)
            """, ("$pair", pair), ("$train", train), ("$at", now.ToString("O")));

        internal static void RenewGuard(SqliteConnection connection, SqliteTransaction transaction,
            string kind, string key, string binding, string train, DateTimeOffset now) =>
            Write(connection, transaction, """
                INSERT INTO merge_train_guard_renewals(kind, guard_key, binding, train_id, recorded_at)
                VALUES($kind, $key, $binding, $train, $at);
                """, ("$kind", kind), ("$key", key), ("$binding", binding), ("$train", train), ("$at", now.ToString("O")));
    }
}
