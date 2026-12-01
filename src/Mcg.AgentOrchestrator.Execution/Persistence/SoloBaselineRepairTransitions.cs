using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal abstract record SoloRepairCheckEvent(string Key)
{
    internal sealed record Claim(string Key) : SoloRepairCheckEvent(Key);
    internal sealed record Deadline(string Key) : SoloRepairCheckEvent(Key);
    internal sealed record AcknowledgeEffect(string Key, string Detail) : SoloRepairCheckEvent(Key);
    internal abstract record Evidence(string Key, SoloRepairCheckReceipt Receipt) : SoloRepairCheckEvent(Key);
    internal sealed record Stage(string Key, SoloRepairCheckReceipt Receipt) : Evidence(Key, Receipt);
    internal sealed record Complete(string Key, SoloRepairCheckReceipt Receipt) : Evidence(Key, Receipt);
}

internal enum SoloRepairCheckState { Requested, Claimed, ExecutionStaged, CheckCompleted, CheckUnresolved }
internal enum SoloRepairCheckTransitionKind { Applied, Replayed, Rejected }
internal enum SoloRepairCheckRejection { None, NoClaim, RequestMismatch, NotDue, AlreadyCompleted, ConflictingEvidence, ExpiredLateExecution }

internal readonly record struct SoloRepairCheckTransitionOutcome(
    SoloRepairCheckTransitionKind Kind, SoloRepairCheckState State,
    SoloRepairCheckRejection Rejection = SoloRepairCheckRejection.None)
{
    internal bool IsTerminal => State is SoloRepairCheckState.CheckCompleted or SoloRepairCheckState.CheckUnresolved;
}

internal static class SoloBaselineRepairTransitions
{
    internal const int RevisionWaitTickLimit = 10;
    private static readonly TimeSpan CheckBudget = TimeSpan.FromMinutes(60);
    internal static readonly TimeSpan MinimumLaunchBudget = TimeSpan.FromMinutes(10);

    internal static SoloRepairRevisionWaitTransitionOutcome Apply(
        SoloBaselineRepairStore store, SoloRepairRevisionWaitEvent waitEvent)
    {
        using var db = store.Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var outcome = ApplyRevisionWait(transaction, waitEvent);
        transaction.Commit();
        return outcome;
    }

    internal static SoloRepairMissingRevisions? ReadEscalatedRevisionWait(SoloBaselineRepairStore store, string goal)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT missing FROM solo_repair_revision_wait WHERE goal = $key AND state = $state
            """, ("$key", goal), ("$state", nameof(SoloRepairRevisionWaitState.RevisionWaitEscalated)));
        return command.ExecuteScalar() is long missing ? (SoloRepairMissingRevisions)missing : null;
    }

    private static SoloRepairRevisionWaitTransitionOutcome ApplyRevisionWait(
        SqliteTransaction transaction, SoloRepairRevisionWaitEvent waitEvent)
    {
        var row = ReadRevisionWait(transaction, waitEvent.Goal);
        var state = row?.State ?? SoloRepairRevisionWaitState.Absent;
        var missing = row?.Missing ?? SoloRepairMissingRevisions.None;
        var ticks = row?.Ticks ?? [];

        if (waitEvent is SoloRepairRevisionWaitEvent.MissingObserved observation)
        {
            if (observation.Missing == SoloRepairMissingRevisions.None ||
                (observation.Missing & ~(SoloRepairMissingRevisions.Candidate | SoloRepairMissingRevisions.Integration)) != 0)
                throw new ArgumentOutOfRangeException(nameof(waitEvent), "A missing revision observation must name the missing roles.");

            var previous = Array.Find(ticks, tick => tick.Tick == observation.Tick);
            if (previous is not null)
                return previous.Missing == observation.Missing
                    ? new(SoloRepairCheckTransitionKind.Replayed, state, ticks.Length, missing)
                    : new(SoloRepairCheckTransitionKind.Rejected, state, ticks.Length, missing,
                        SoloRepairRevisionWaitRejection.ConflictingObservation);
        }

        if (state == SoloRepairRevisionWaitState.RevisionWaitEscalated)
            return new(SoloRepairCheckTransitionKind.Rejected, state, ticks.Length, missing,
                SoloRepairRevisionWaitRejection.AlreadyEscalated);

        switch (waitEvent)
        {
            case SoloRepairRevisionWaitEvent.Resolved when state != SoloRepairRevisionWaitState.AwaitingCurrentRevisions:
                return new(SoloRepairCheckTransitionKind.Replayed, state, ticks.Length, missing);
            case SoloRepairRevisionWaitEvent.Resolved:
                state = SoloRepairRevisionWaitState.Resolved;
                missing = SoloRepairMissingRevisions.None;
                break;
            case SoloRepairRevisionWaitEvent.MissingObserved tick:
                var counted = new RevisionWaitTick(tick.Tick, tick.Missing);
                ticks = state == SoloRepairRevisionWaitState.AwaitingCurrentRevisions ? [.. ticks, counted] : [counted];
                state = ticks.Length == RevisionWaitTickLimit
                    ? SoloRepairRevisionWaitState.RevisionWaitEscalated
                    : SoloRepairRevisionWaitState.AwaitingCurrentRevisions;
                missing = tick.Missing;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(waitEvent));
        }

        Write(transaction, """
            INSERT INTO solo_repair_revision_wait (goal, state, missing, counted_ticks)
            VALUES ($key, $state, $missing, $ticks)
            ON CONFLICT(goal) DO UPDATE SET state = excluded.state, missing = excluded.missing, counted_ticks = excluded.counted_ticks
            """, waitEvent.Goal, ("$state", state.ToString()), ("$missing", (int)missing),
            ("$ticks", JsonSerializer.Serialize(ticks)));
        return new(SoloRepairCheckTransitionKind.Applied, state, ticks.Length, missing);
    }

    private static RevisionWaitRow? ReadRevisionWait(SqliteTransaction transaction, string goal)
    {
        using var command = SoloBaselineRepairStore.Command(transaction.Connection!, """
            SELECT state, missing, counted_ticks FROM solo_repair_revision_wait WHERE goal = $key
            """, ("$key", goal));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        return new(Enum.Parse<SoloRepairRevisionWaitState>(reader.GetString(0)), (SoloRepairMissingRevisions)reader.GetInt32(1),
            JsonSerializer.Deserialize<RevisionWaitTick[]>(reader.GetString(2))
                ?? throw new JsonException("Solo repair revision wait ticks are missing."));
    }

    private sealed record RevisionWaitTick(Guid Tick, SoloRepairMissingRevisions Missing);
    private sealed record RevisionWaitRow(
        SoloRepairRevisionWaitState State, SoloRepairMissingRevisions Missing, RevisionWaitTick[] Ticks);

    internal static bool AdmitsLaunch(SoloBaselineRepairStore store, string key, TimeProvider clock)
    {
        using var db = store.Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var row = ReadCheck(transaction, key);
        return row?.Result is null && (row?.ClaimedAt is not { } claimedAt ||
            CheckBudget.Ticks - (clock.GetUtcNow().UtcTicks - claimedAt) >= MinimumLaunchBudget.Ticks);
    }

    internal static SoloRepairCheckTransitionOutcome Apply(
        SoloBaselineRepairStore store, SoloRepairCheckEvent checkEvent, TimeProvider clock)
    {
        using var db = store.Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var outcome = ApplyInTransaction(store, checkEvent, clock.GetUtcNow().UtcTicks, transaction);
        transaction.Commit();
        return outcome;
    }

    private static SoloRepairCheckTransitionOutcome ApplyInTransaction(SoloBaselineRepairStore store,
        SoloRepairCheckEvent checkEvent, long now, SqliteTransaction transaction)
    {
        var key = checkEvent.Key;
        var row = ReadCheck(transaction, key);
        var state = row?.State ?? SoloRepairCheckState.Requested;

        if (checkEvent is SoloRepairCheckEvent.AcknowledgeEffect effect)
        {
            if (row is null)
            {
                var receipt = new SoloRepairCheckReceipt("passed", effect.Detail, []);
                Write(transaction, "INSERT INTO solo_repair_check (request_key, result) VALUES ($key, $result)",
                    key, ("$result", JsonSerializer.Serialize(receipt)));
                return Applied(SoloRepairCheckState.CheckCompleted);
            }

            // The effect key is its idempotency identity. Keep the first delivery's detail.
            return row is { ClaimedAt: null, Result: { Outcome: "passed", Proof: null } }
                ? Replayed(state)
                : Rejected(state, SoloRepairCheckRejection.ConflictingEvidence);
        }

        if (row is null)
        {
            if (checkEvent is not SoloRepairCheckEvent.Claim)
                return Rejected(state, SoloRepairCheckRejection.NoClaim);

            Write(transaction, "INSERT INTO solo_repair_check (request_key, claimed_at_utc_ticks) VALUES ($key, $now)",
                key, ("$now", now));
            return Applied(SoloRepairCheckState.Claimed);
        }

        if (checkEvent is SoloRepairCheckEvent.Evidence evidence && !MatchesRequest(store, key, evidence.Receipt))
            return Rejected(state, SoloRepairCheckRejection.RequestMismatch);

        if (row.Result is not null)
            return checkEvent is SoloRepairCheckEvent.Evidence
                ? Rejected(state, SoloRepairCheckRejection.AlreadyCompleted)
                : Replayed(state);

        var isIdenticalStage = checkEvent is SoloRepairCheckEvent.Stage stage && row.StagedJson is not null
            && JsonSerializer.Serialize(stage.Receipt) == JsonSerializer.Serialize(Deserialize(row.StagedJson));
        if (row.ClaimedAt is { } claimedAt && now - claimedAt >= CheckBudget.Ticks)
        {
            var result = row.StagedJson is { } stagedJson && MatchesRequest(store, key, Deserialize(stagedJson))
                ? stagedJson
                : JsonSerializer.Serialize(new SoloRepairCheckReceipt("unresolved",
                    "The Solo repair check reached its 60-minute deadline.", []));
            var terminal = RecordResult(transaction, key, result);
            return checkEvent switch
            {
                SoloRepairCheckEvent.Stage when isIdenticalStage => Replayed(terminal),
                SoloRepairCheckEvent.Evidence => Rejected(terminal, SoloRepairCheckRejection.ExpiredLateExecution),
                _ => Applied(terminal)
            };
        }

        if (checkEvent is SoloRepairCheckEvent.Stage && row.StagedJson is not null && !isIdenticalStage)
            return Rejected(state, SoloRepairCheckRejection.ConflictingEvidence);

        // Legacy claims have no historical time to recover. Persist the first valid observation.
        if (row.ClaimedAt is null)
        {
            Write(transaction, "UPDATE solo_repair_check SET claimed_at_utc_ticks = $now WHERE request_key = $key",
                key, ("$now", now));
            if (checkEvent is SoloRepairCheckEvent.Deadline) return Applied(state);
        }

        return checkEvent switch
        {
            SoloRepairCheckEvent.Claim => Replayed(state),
            SoloRepairCheckEvent.Deadline => Rejected(state, SoloRepairCheckRejection.NotDue),
            SoloRepairCheckEvent.Stage when isIdenticalStage => Replayed(state),
            SoloRepairCheckEvent.Stage incoming => Stage(transaction, key, incoming.Receipt),
            SoloRepairCheckEvent.Complete incoming =>
                Applied(RecordResult(transaction, key, JsonSerializer.Serialize(incoming.Receipt))),
            _ => throw new InvalidOperationException($"Unsupported check event {checkEvent.GetType().Name}.")
        };
    }

    private static bool MatchesRequest(SoloBaselineRepairStore store, string key, SoloRepairCheckReceipt receipt)
    {
        if (receipt.Proof is null) return true;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(store.ResultDirectory(key)));
        try
        {
            return Path.GetFullPath(receipt.Proof.Path).StartsWith(root + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static SoloRepairCheckTransitionOutcome Stage(SqliteTransaction transaction, string key, SoloRepairCheckReceipt receipt)
    {
        Write(transaction, "INSERT INTO solo_repair_check_execution (request_key, result) VALUES ($key, $result)",
            key, ("$result", JsonSerializer.Serialize(receipt)));
        return Applied(SoloRepairCheckState.ExecutionStaged);
    }

    private static SoloRepairCheckState RecordResult(SqliteTransaction transaction, string key, string result)
    {
        if (Write(transaction, "UPDATE solo_repair_check SET result = $result WHERE request_key = $key AND result IS NULL",
            key, ("$result", result)) != 1)
            throw new InvalidOperationException($"Could not record a terminal Solo repair check result for {key}.");
        Write(transaction, "DELETE FROM solo_repair_check_execution WHERE request_key = $key", key);
        return TerminalState(Deserialize(result));
    }

    private static CheckRow? ReadCheck(SqliteTransaction transaction, string key)
    {
        using var command = SoloBaselineRepairStore.Command(transaction.Connection!, """
            SELECT claimed.claimed_at_utc_ticks, claimed.result, staged.result
            FROM solo_repair_check AS claimed
            LEFT JOIN solo_repair_check_execution AS staged ON staged.request_key = claimed.request_key
            WHERE claimed.request_key = $key
            """, ("$key", key));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new CheckRow(
            reader.IsDBNull(0) ? null : reader.GetInt64(0),
            reader.IsDBNull(1) ? null : Deserialize(reader.GetString(1)),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static int Write(SqliteTransaction transaction, string sql, string key, params (string, object)[] parameters)
    {
        using var command = SoloBaselineRepairStore.Command(transaction.Connection!, sql, [("$key", key), .. parameters]);
        command.Transaction = transaction;
        return command.ExecuteNonQuery();
    }

    private static SoloRepairCheckReceipt Deserialize(string json) =>
        JsonSerializer.Deserialize<SoloRepairCheckReceipt>(json) ?? throw new JsonException("A Solo repair check receipt is missing.");

    private static SoloRepairCheckState TerminalState(SoloRepairCheckReceipt receipt) =>
        receipt.Outcome == "unresolved" ? SoloRepairCheckState.CheckUnresolved : SoloRepairCheckState.CheckCompleted;

    private static SoloRepairCheckTransitionOutcome Applied(SoloRepairCheckState state) =>
        new(SoloRepairCheckTransitionKind.Applied, state);

    private static SoloRepairCheckTransitionOutcome Replayed(SoloRepairCheckState state) =>
        new(SoloRepairCheckTransitionKind.Replayed, state);

    private static SoloRepairCheckTransitionOutcome Rejected(SoloRepairCheckState state, SoloRepairCheckRejection reason) =>
        new(SoloRepairCheckTransitionKind.Rejected, state, reason);

    private sealed record CheckRow(long? ClaimedAt, SoloRepairCheckReceipt? Result, string? StagedJson)
    {
        internal SoloRepairCheckState State => Result is { } receipt ? TerminalState(receipt) :
            StagedJson is not null ? SoloRepairCheckState.ExecutionStaged : SoloRepairCheckState.Claimed;
    }
}
