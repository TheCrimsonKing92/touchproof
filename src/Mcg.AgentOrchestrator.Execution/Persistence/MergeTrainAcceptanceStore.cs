using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;
using static Mcg.AgentOrchestrator.Infrastructure.MergeTrainReceiptTransitions;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed record MergeTrainCoverage(GoalId GoalId, string TrainId, string ReceiptId, bool Landed);
public sealed record MergeTrainReceiptInvalidation(
    string TrainId,
    string ReceiptId,
    MergeTrainInvalidationReason Reason,
    string Detail,
    DateTimeOffset InvalidatedAt);

public sealed record MergeTrainLandingRecovery(
    MergeTrainReceipt Receipt,
    string CommitRevision,
    IReadOnlyList<MergeTrainCoverage> Coverage);

public sealed class MergeTrainAcceptanceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string PassReconciliationPredicate = $"""
        CASE WHEN json_valid(payload_json)
            THEN json_extract(payload_json, '$.outcome') = {(int)MergeTrainGateOutcome.Passed}
             AND json_extract(payload_json, '$.validForLanding') = 1
             AND json_extract(payload_json, '$.gateExitCode') = 0
             AND json_extract(payload_json, '$.invalidation') IS NULL
             AND json_extract(payload_json, '$.recoveryEscalation') IS NULL
             ELSE 0 END
        """;
    private readonly string _databasePath;
    private readonly bool _readOnly;
    private readonly TimeProvider _clock;
    private readonly bool _hasGuardRenewals;

    public MergeTrainAcceptanceStore(string databasePath) : this(databasePath, TimeProvider.System)
    {
    }

    internal MergeTrainAcceptanceStore(string databasePath, TimeProvider clock) : this(databasePath, false, clock)
    {
        Setup(_databasePath);
        _hasGuardRenewals = true;
    }

    private MergeTrainAcceptanceStore(string databasePath, bool readOnly, TimeProvider clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
        _readOnly = readOnly;
        _clock = clock;
    }

    public static MergeTrainAcceptanceStore OpenReadOnly(string dbPath)
    {
        if (!File.Exists(dbPath))
            throw SchemaSetupRequired(dbPath, StoreSchemaState.Missing);

        var store = new MergeTrainAcceptanceStore(dbPath, true, TimeProvider.System);
        using var connection = store.Open();
        var state = StoreSchemaVersions.Verify(connection, StoreSchemaRegistry.MergeTrainAcceptance);
        if (state != StoreSchemaState.Current)
            throw StoreSchemaDiagnostics.WithCompatibility(SchemaSetupRequired(dbPath, state), state,
                connection, StoreSchemaRegistry.MergeTrainAcceptance, dbPath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE name='merge_train_guard_renewals' AND type='table';";
        return command.ExecuteScalar() is null ? store : new MergeTrainAcceptanceStore(dbPath, true, TimeProvider.System, true);
    }

    private MergeTrainAcceptanceStore(string databasePath, bool readOnly, TimeProvider clock, bool hasGuardRenewals)
        : this(databasePath, readOnly, clock) => _hasGuardRenewals = hasGuardRenewals;

    private static InvalidOperationException SchemaSetupRequired(string dbPath, StoreSchemaState state) =>
        new($"Merge train acceptance store '{dbPath}' schema is {state} (expected version {StoreSchemaRegistry.MergeTrainAcceptance.CurrentVersion}); run setup.");

    public static void Setup(string dbPath)
    {
        var directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        using var connection = OpenConnection(dbPath, readOnly: false);
        var state = StoreSchemaVersions.Verify(connection, StoreSchemaRegistry.MergeTrainAcceptance);
        if (state == StoreSchemaState.Newer)
            return;

        using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS merge_train_receipts(
                    train_id TEXT PRIMARY KEY,
                    receipt_id TEXT NOT NULL UNIQUE,
                    payload_json TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS merge_train_landings(
                    train_id TEXT PRIMARY KEY REFERENCES merge_train_receipts(train_id),
                    receipt_id TEXT NOT NULL,
                    commit_revision TEXT NOT NULL,
                    prior_integration_revision TEXT NULL,
                    state TEXT NOT NULL CHECK(state IN ('prepared','finalized')),
                    updated_at TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS merge_train_ejections(
                    ejection_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    train_attempt_id TEXT NOT NULL,
                    goal_id TEXT NOT NULL,
                    reason TEXT NOT NULL,
                    conflict_paths_json TEXT NOT NULL,
                    detail TEXT NOT NULL,
                    recorded_at TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS merge_train_implicated_candidates(
                    goal_id TEXT NOT NULL,
                    candidate_revision TEXT NOT NULL,
                    train_id TEXT NOT NULL,
                    observed_main_revision TEXT NOT NULL,
                    recorded_at TEXT NOT NULL,
                    PRIMARY KEY(goal_id, candidate_revision));
                CREATE TABLE IF NOT EXISTS merge_train_pair_suppressions(
                    pair_fingerprint TEXT PRIMARY KEY,
                    train_id TEXT NOT NULL,
                    created_at TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS merge_train_guard_renewals(
                    kind TEXT NOT NULL,
                    guard_key TEXT NOT NULL,
                    binding TEXT NOT NULL,
                    train_id TEXT NOT NULL,
                    recorded_at TEXT NOT NULL,
                    PRIMARY KEY(kind, guard_key, binding, recorded_at));
                CREATE TABLE IF NOT EXISTS merge_train_bisection_outcomes(
                    receipt_id TEXT PRIMARY KEY,
                    train_id TEXT NOT NULL,
                    result_json TEXT NOT NULL);
                """;
            command.ExecuteNonQuery();
            command.CommandText = $"""
                CREATE INDEX IF NOT EXISTS ix_merge_train_pass_reconciliation
                ON merge_train_receipts(train_id) WHERE {PassReconciliationPredicate};
                """;
            command.ExecuteNonQuery();
            EnsureMemberIndex(connection, transaction);
            PassedPairReservationStreakTable.EnsureSchema(connection, transaction);
            MergeTrainMemberRecheckStoreSetup.EnsureSchema(connection, transaction);
            if (state != StoreSchemaState.Current)
                StoreSchemaVersions.UpgradeToCurrent(connection, StoreSchemaRegistry.MergeTrainAcceptance);
            transaction.Commit();
        }
        catch
        {
            try { transaction.Rollback(); } catch { }
            throw;
        }
    }

    private static void EnsureMemberIndex(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='merge_train_receipt_members';";
        if ((long)command.ExecuteScalar()! != 0)
        {
            return;
        }

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS merge_train_receipt_members(
                goal_id TEXT NOT NULL,
                train_id TEXT NOT NULL REFERENCES merge_train_receipts(train_id),
                PRIMARY KEY(goal_id, train_id));
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT train_id, payload_json FROM merge_train_receipts;";
        var rows = new List<(string TrainId, string Payload)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var row in rows)
        {
            ReceiptDto? dto;
            try
            {
                dto = JsonSerializer.Deserialize<ReceiptDto>(row.Payload, JsonOptions);
            }
            catch (JsonException)
            {
                // Unreadable legacy receipts contribute no membership rows.
                continue;
            }
            if (dto?.Members is not null)
            {
                Persistence.WriteReceiptMembers(connection, transaction, row.TrainId, dto.Members);
            }
        }
    }

    public MergeTrainReceipt SaveGateReceipt(MergeTrainReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var train = receipt.Identity.Value;
        var existing = ReadReceipt(connection, train, transaction);
        var state = ReadState(connection, transaction, train, existing);
        var passing = receipt.Outcome == MergeTrainGateOutcome.Passed || receipt.ValidForLanding;
        var coherent = state.Stage is Stage.Absent or Stage.Invalidated && passing &&
            receipt.GateExitCode == 0 && AcceptanceCohortGateEvidence.HasCoherentTrxEvidence(receipt.GateTestResultPaths);
        var gateRecorded = state.Stage != Stage.Invalidated ||
            (existing is not null && receipt.CompletedAt > existing.CompletedAt &&
             HasFreshGateEvidence(receipt, existing, coherent));
        var decision = Apply(state, new Save(GenerationOf(receipt),
            coherent && receipt is { Outcome: MergeTrainGateOutcome.Passed, ValidForLanding: true },
            gateRecorded), _clock.GetUtcNow());
        if (decision.Result == Result.Replay)
            return FromDto(existing!);
        if (passing && !coherent)
        {
            throw new ArgumentException(
                "A passing merge train receipt requires exit code zero and coherent TRX evidence.",
                nameof(receipt));
        }
        if (decision.Result == Result.Rejected)
            throw new InvalidOperationException(decision.Reason);
        receipt = CaptureEvidence(WithInfrastructureAttribution(receipt), freshGeneration: existing is not null);
        Persistence.SaveReceipt(connection, transaction, train, receipt.ReceiptId,
            JsonSerializer.Serialize(ToDto(receipt), JsonOptions));
        Persistence.WriteReceiptMembers(connection, transaction, train, receipt.Identity.Members);
        transaction.Commit();
        return receipt;
    }

    private static MergeTrainReceipt WithInfrastructureAttribution(MergeTrainReceipt receipt)
    {
        if (receipt.Outcome != MergeTrainGateOutcome.InfrastructureFailure)
            return receipt with { InfrastructureReasonCode = null, InfrastructureDetail = null };

        var detail = receipt.InfrastructureDetail;
        if (string.IsNullOrWhiteSpace(detail))
        {
            detail = "Infrastructure attribution detail was unavailable.";
            if (receipt.FailedChecks.FirstOrDefault() is { Length: > 0 } failedCheck)
                detail += $" Failed check: {failedCheck}";
        }

        return receipt with
        {
            InfrastructureReasonCode = string.IsNullOrWhiteSpace(receipt.InfrastructureReasonCode)
                ? MergeTrainReceipt.UnspecifiedInfrastructureReasonCode : receipt.InfrastructureReasonCode,
            InfrastructureDetail = OneLineText.Flatten(detail,
                new(CollapseCrLf: false, ReplaceNel: false, MaxLength: MergeTrainReceipt.InfrastructureDetailLimit))
        };
    }

    private static bool HasFreshGateEvidence(MergeTrainReceipt receipt, ReceiptDto previous, bool coherent)
    {
        if (receipt.GateAttemptId is { Length: > 0 } attempt && attempt != previous.GateAttemptId)
            return true;
        if (!coherent) return false;
        var previousHashes = (previous.GateEvidenceArtifacts ?? []).Where(artifact => artifact.Kind == "trx")
            .Select(artifact => artifact.Sha256).Order(StringComparer.Ordinal);
        var currentHashes = receipt.GateTestResultPaths.Select(path => Artifact("trx", path).Sha256)
            .Order(StringComparer.Ordinal);
        return !previousHashes.SequenceEqual(currentHashes, StringComparer.Ordinal);
    }

    public MergeTrainReceipt InvalidateLanding(string trainId, MergeTrainInvalidationReason reason, string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trainId);
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        if (!Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));

        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var dto = ReadReceipt(connection, trainId, transaction) ??
            throw new InvalidOperationException("Merge train receipt was missing during invalidation.");
        var now = _clock.GetUtcNow();
        var decision = Apply(ReadState(connection, transaction, trainId, dto), new Invalidate(reason, detail), now);
        if (decision.Result == Result.Rejected)
            throw new InvalidOperationException(decision.Reason);
        dto = WriteDisposition(connection, transaction, trainId, dto, decision, now);
        transaction.Commit();
        return FromDto(dto);
    }

    public MergeTrainReceipt? TryReadReceipt(string trainId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trainId);
        using var connection = Open();
        var dto = ReadReceipt(connection, trainId);
        return dto is { Invalidation: null, RecoveryEscalation: null } ? FromDto(dto) : null;
    }

    public MergeTrainReceipt? TryReadReceiptByGateAttemptId(string gateAttemptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gateAttemptId);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT payload_json FROM merge_train_receipts
            WHERE json_extract(payload_json, '$.gateAttemptId') = $id
            ORDER BY rowid DESC, train_id COLLATE BINARY;
            """;
        command.Parameters.AddWithValue("$id", gateAttemptId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var dto = DeserializeReceipt(reader.GetString(0));
            if (dto is { Invalidation: null, RecoveryEscalation: null })
                return FromDto(dto);
        }
        return null;
    }

    internal MergeTrainReceipt? TryReadReceiptByReceiptId(string receiptId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload_json FROM merge_train_receipts WHERE receipt_id=$receipt;";
        command.Parameters.AddWithValue("$receipt", receiptId);
        var dto = command.ExecuteScalar() is string payload ? DeserializeReceipt(payload) : null;
        return dto is { Invalidation: null, RecoveryEscalation: null } ? FromDto(dto) : null;
    }

    public MergeTrainReceiptInvalidation? TryReadInvalidation(string trainId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trainId);
        using var connection = Open();
        var dto = ReadReceipt(connection, trainId);
        return dto?.Invalidation is { } record
            ? new(trainId, dto.ReceiptId, Enum.Parse<MergeTrainInvalidationReason>(record.Reason),
                record.Detail, record.InvalidatedAt)
            : null;
    }

    private static ReceiptDto? ReadReceipt(SqliteConnection connection, string trainId, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT payload_json FROM merge_train_receipts WHERE train_id=$train;";
        command.Parameters.AddWithValue("$train", trainId);
        var payload = command.ExecuteScalar() as string;
        return payload is null ? null : DeserializeReceipt(payload);
    }

    private static ReceiptDto DeserializeReceipt(string payload) =>
        JsonSerializer.Deserialize<ReceiptDto>(payload, JsonOptions)
            ?? throw new JsonException("Malformed train receipt payload.");

    internal static Generation GenerationOf(MergeTrainReceipt receipt) => new(receipt.ReceiptId, receipt.CompletedAt);

    private static Stage ReceiptStage(ReceiptDto dto) => dto switch
    {
        { RecoveryEscalation: not null } => Stage.RecoveryEscalated,
        { Invalidation: not null } => Stage.Invalidated,
        { Outcome: MergeTrainGateOutcome.Passed, ValidForLanding: true, GateExitCode: 0 } => Stage.Passed,
        _ => Stage.NonLandingOutcome
    };

    private static State ReadState(SqliteConnection connection, SqliteTransaction transaction, string train, ReceiptDto? dto)
    {
        if (dto is null) return new(Stage.Absent);
        var stage = ReceiptStage(dto);
        var generation = new Generation(dto.ReceiptId, dto.CompletedAt);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT receipt_id, commit_revision, prior_integration_revision, state, updated_at
            FROM merge_train_landings WHERE train_id=$train;
            """;
        command.Parameters.AddWithValue("$train", train);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return new(stage, generation, Wait: dto.Wait);
        if (reader.GetString(3) == "finalized") return new(Stage.Finalized, generation, Wait: dto.Wait);
        var intent = new Intent(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
            DateTimeOffset.Parse(reader.GetString(4), System.Globalization.CultureInfo.InvariantCulture));
        if (stage == Stage.Passed)
            stage = reader.GetString(0) == dto.ReceiptId ? Stage.Prepared : Stage.RecoveryEscalated;
        return new(stage, generation, intent, dto.Wait);
    }

    private static ReceiptDto WriteDisposition(SqliteConnection connection, SqliteTransaction transaction,
        string train, ReceiptDto dto, Decision decision, DateTimeOffset now)
    {
        if (decision.Result != Result.Applied) return dto;
        dto = dto with { Wait = decision.State.Wait };
        if (decision.Invalidation is { } reason)
            dto = dto with { Invalidation = new(reason.ToString(), decision.Reason[..Math.Min(1024, decision.Reason.Length)], now) };
        if (decision.State.Stage == Stage.RecoveryEscalated && dto.RecoveryEscalation is null)
            dto = dto with { RecoveryEscalation = decision.Reason };
        Persistence.UpdateReceipt(connection, transaction, train, JsonSerializer.Serialize(dto, JsonOptions));
        return dto;
    }

    internal bool ObserveMemberWait(MergeTrainReceipt receipt, bool released)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var train = receipt.Identity.Value;
        var dto = ReadReceipt(connection, train, transaction);
        var state = ReadState(connection, transaction, train, dto);
        if (state.Generation != GenerationOf(receipt)) return false;
        var now = _clock.GetUtcNow();
        Event change = released ? new Invalidate(MergeTrainInvalidationReason.HoldReleased, "Member hold released.")
            : new MemberHoldStarted();
        var decision = Apply(state, change, now);
        WriteDisposition(connection, transaction, train, dto!, decision, now);
        transaction.Commit();
        return decision.State.Stage == Stage.Passed;
    }

    internal (IReadOnlySet<Generation> Waiting, IReadOnlyList<Generation> Prepared,
        IReadOnlyList<(string Train, Generation Generation, GoalId[] Members, PassDecision Decision)> Expired) ReconcilePassedReceipts(
        Guid pass, IReadOnlySet<Generation> activeHolds,
        IReadOnlyDictionary<string, (Generation Generation, PassDecision Decision)>? decisions = null,
        bool suppressed = false)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT r.train_id, r.payload_json, l.train_id IS NOT NULL
            FROM merge_train_receipts r
            LEFT JOIN merge_train_landings l ON l.train_id=r.train_id
            WHERE {PassReconciliationPredicate}
              AND (l.train_id IS NULL OR (l.state='prepared' AND l.receipt_id=r.receipt_id));
            """;
        var waiting = new List<(string Train, ReceiptDto Receipt)>();
        var prepared = new List<Generation>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var dto = JsonSerializer.Deserialize<ReceiptDto>(reader.GetString(1), JsonOptions)!;
                if (reader.GetBoolean(2))
                    prepared.Add(new(dto.ReceiptId, dto.CompletedAt));
                else
                    waiting.Add((reader.GetString(0), dto));
            }
        }
        var expired = new List<(string, Generation, GoalId[], PassDecision)>();
        var stillWaiting = new HashSet<Generation>();
        var now = _clock.GetUtcNow();
        var remaining = decisions?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal) ?? [];
        foreach (var (train, dto) in waiting)
        {
            var generation = new Generation(dto.ReceiptId, dto.CompletedAt);
            PassDecided change;
            if (remaining.Remove(train, out var submitted) && submitted.Generation == generation)
                change = new(submitted.Decision, activeHolds.Contains(generation));
            else if (suppressed)
                change = new(new(pass, DecisionKind.Suppressed, "DrainAdmissionOnly drainAdmissionOnly=true", "drain", "drain-exit"), false);
            else
                change = new(new(pass, DecisionKind.Defer, "Unobserved \"receipt not offered to this admission pass\"",
                    "receipt-admission", "next-owning-pass"), activeHolds.Contains(generation), InitializeOnly: true);
            var decision = Apply(new(ReceiptStage(dto), generation, Wait: dto.Wait),
                change, now);
            WriteDisposition(connection, transaction, train, dto, decision, now);
            if (decision.State.Stage == Stage.Passed) stillWaiting.Add(generation);
            if (decision.Invalidation == MergeTrainInvalidationReason.UnusedPassedExpired)
                expired.Add((train, generation, dto.Members.Select(member => member.GoalId).ToArray(),
                    decision.State.Wait!.LastDecision!));
        }
        // A landing or member observation can dispose of a snapshot generation before this transaction.
        foreach (var (train, submitted) in remaining)
        {
            var dto = ReadReceipt(connection, train, transaction);
            var state = ReadState(connection, transaction, train, dto);
            if (state.Generation != submitted.Generation) continue;
            var decision = Apply(state, new PassDecided(submitted.Decision, ActiveHold: true), now);
            WriteDisposition(connection, transaction, train, dto!, decision, now);
        }
        transaction.Commit();
        return (stillWaiting, prepared, expired);
    }

    internal Wait? ReadReceiptWait(string trainId)
    {
        using var connection = Open();
        return ReadReceipt(connection, trainId)?.Wait;
    }

    internal IReadOnlyList<MergeTrainReceipt> ReadWaitingPassedReceipts()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT r.payload_json FROM merge_train_receipts r
            LEFT JOIN merge_train_landings l ON l.train_id=r.train_id
            WHERE {PassReconciliationPredicate} AND l.train_id IS NULL;
            """;
        using var reader = command.ExecuteReader();
        var waiting = new List<MergeTrainReceipt>();
        while (reader.Read())
            waiting.Add(FromDto(JsonSerializer.Deserialize<ReceiptDto>(reader.GetString(0), JsonOptions)!));
        return waiting;
    }

    public IReadOnlyList<MergeTrainReceipt> ReadReceiptsSince(DateTimeOffset since)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload_json FROM merge_train_receipts;";
        using var reader = command.ExecuteReader();
        var receipts = new List<MergeTrainReceipt>();
        while (reader.Read())
        {
            var receipt = FromDto(JsonSerializer.Deserialize<ReceiptDto>(reader.GetString(0), JsonOptions)!);
            if (receipt.CompletedAt >= since) receipts.Add(receipt);
        }
        return receipts.OrderBy(receipt => receipt.CompletedAt)
            .ThenBy(receipt => receipt.ReceiptId, StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<MergeTrainReceipt> ReadReceiptsForGoal(GoalId goalId) =>
        ReadReceiptsForGoal(goalId, payloadDeserialized: null);

    internal IReadOnlyList<MergeTrainReceipt> ReadReceiptsForGoal(GoalId goalId, Action? payloadDeserialized)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.payload_json FROM merge_train_receipt_members m
            JOIN merge_train_receipts r ON r.train_id=m.train_id
            WHERE m.goal_id=$goal;
            """;
        command.Parameters.AddWithValue("$goal", goalId.Value);
        using var reader = command.ExecuteReader();
        var receipts = new List<MergeTrainReceipt>();
        while (reader.Read())
        {
            receipts.Add(FromDto(JsonSerializer.Deserialize<ReceiptDto>(reader.GetString(0), JsonOptions)!));
            payloadDeserialized?.Invoke();
        }
        return receipts.OrderBy(receipt => receipt.CompletedAt)
            .ThenBy(receipt => receipt.ReceiptId, StringComparer.Ordinal).ToArray();
    }

    public IReadOnlySet<string> ReadFinalizedLandingTrainIds()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT train_id FROM merge_train_landings WHERE state='finalized';";
        using var reader = command.ExecuteReader();
        var trainIds = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) trainIds.Add(reader.GetString(0));
        return trainIds;
    }

    public IReadOnlyList<MergeTrainReceipt> ReadPassedReceiptsForGoal(GoalId goalId) =>
        ReadPassedReceiptsForGoal(goalId, forReplay: false);

    internal IReadOnlyList<MergeTrainReceipt> ReadReplayCandidatesForGoal(GoalId goalId) =>
        ReadPassedReceiptsForGoal(goalId, forReplay: true);

    private IReadOnlyList<MergeTrainReceipt> ReadPassedReceiptsForGoal(GoalId goalId, bool forReplay)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.payload_json FROM merge_train_receipt_members m
            JOIN merge_train_receipts r ON r.train_id=m.train_id
            WHERE m.goal_id=$goal
              AND ($forReplay=0 OR NOT EXISTS (SELECT 1 FROM merge_train_landings l
                  WHERE l.train_id=r.train_id AND l.state='finalized'));
            """;
        command.Parameters.AddWithValue("$goal", goalId.Value);
        command.Parameters.AddWithValue("$forReplay", forReplay ? 1 : 0);
        using var reader = command.ExecuteReader();
        var receipts = new List<MergeTrainReceipt>();
        while (reader.Read())
        {
            var dto = JsonSerializer.Deserialize<ReceiptDto>(reader.GetString(0), JsonOptions)!;
            if (ReceiptStage(dto) != Stage.Passed) continue;
            var receipt = FromDto(dto);
            if (receipt.HasAuthoritativeLandingEvidence)
            {
                receipts.Add(receipt);
            }
        }

        return receipts
            .OrderByDescending(receipt => receipt.CompletedAt)
            .ThenByDescending(receipt => receipt.ReceiptId, StringComparer.Ordinal)
            .ToArray();
    }

    public IReadOnlyList<GoalFinalizedLanding> ReadFinalizedLandingsForGoal(GoalId goalId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.receipt_id, r.payload_json, l.commit_revision
            FROM merge_train_receipt_members m
            JOIN merge_train_receipts r ON r.train_id=m.train_id
            JOIN merge_train_landings l ON l.train_id=r.train_id AND l.receipt_id=r.receipt_id
            WHERE m.goal_id=$goal AND l.state='finalized';
            """;
        command.Parameters.AddWithValue("$goal", goalId.Value);
        using var reader = command.ExecuteReader();
        var landings = new List<GoalFinalizedLanding>();
        while (reader.Read())
        {
            ReceiptDto? receipt;
            try
            {
                receipt = JsonSerializer.Deserialize<ReceiptDto>(reader.GetString(1), JsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }

            if (receipt is not { Outcome: MergeTrainGateOutcome.Passed, ValidForLanding: true, GateExitCode: 0 })
                continue;
            var member = receipt.Members?.FirstOrDefault(member => member.GoalId == goalId);
            if (member is not null)
                landings.Add(new GoalFinalizedLanding(
                    "merge-train-receipt", reader.GetString(0), member.CandidateRevision, reader.GetString(2)));
        }

        return landings.OrderBy(landing => landing.ReceiptId, StringComparer.Ordinal).ToArray();
    }

    private const string OwnChangeImplicationPrefix = "own-change:";

    internal static string OwnChangeImplicationToken(string identity) => OwnChangeImplicationPrefix + identity;

    public void RecordTrainImplicatedCandidate(
        GoalId goalId, string candidateRevision, string trainId, string observedMainRevision) =>
        RecordTrainImplication(goalId, candidateRevision, trainId, observedMainRevision, ownChangeToken: null);

    internal void RecordTrainImplicatedOwnChange(
        GoalId goalId, string identity, string candidateRevision, string trainId, string observedMainRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        RecordTrainImplication(goalId, candidateRevision, trainId, observedMainRevision, OwnChangeImplicationToken(identity));
    }

    private void RecordTrainImplication(
        GoalId goalId, string candidateRevision, string trainId, string observedMainRevision, string? ownChangeToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(trainId);
        ArgumentException.ThrowIfNullOrWhiteSpace(observedMainRevision);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _clock.GetUtcNow();

        // Keep the exact-revision guard for legacy pair-cohort selection. The own-change guard
        // is durable so a goal returning to an implicated change is still excluded from trains.
        RecordImplication(connection, transaction, goalId, candidateRevision, trainId, observedMainRevision, now);
        if (ownChangeToken is not null)
            RecordImplication(connection, transaction, goalId, ownChangeToken, trainId, observedMainRevision, now);
        transaction.Commit();
    }

    private static void RecordImplication(SqliteConnection connection, SqliteTransaction transaction,
        GoalId goalId, string candidate, string trainId, string observedMainRevision, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT recorded_at FROM merge_train_implicated_candidates
            WHERE goal_id=$goal AND candidate_revision=$candidate;
            """;
        command.Parameters.AddWithValue("$goal", goalId.Value);
        command.Parameters.AddWithValue("$candidate", candidate);
        var since = command.ExecuteScalar() as string;
        if (IsOwnChangeImplication(candidate))
        {
            if (since is null)
                Persistence.RecordImplication(connection, transaction, goalId, candidate, trainId, observedMainRevision, now);
            return;
        }

        var key = $"{goalId.Value}:{candidate}";
        var guard = since is null ? new(Stage.Absent) : ReadGuard(since, now);
        if (since is not null && guard.GuardSince is null)
            guard = ReadRenewal(connection, transaction, "implication", key, now);
        var decision = Apply(guard, new GuardAdded(), now);
        if (decision.Result == Result.Applied)
        {
            if (since is not null)
                Persistence.RenewGuard(connection, transaction, "implication", key, observedMainRevision, trainId,
                    decision.State.GuardSince!.Value);
            else
                Persistence.RecordImplication(connection, transaction, goalId, candidate, trainId,
                    observedMainRevision, decision.State.GuardSince!.Value);
        }
    }

    private static bool IsOwnChangeImplication(string candidate) => candidate.StartsWith(OwnChangeImplicationPrefix, StringComparison.Ordinal);

    public IReadOnlySet<string> ReadTrainImplicatedCandidateKeys()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT goal_id, candidate_revision, recorded_at FROM merge_train_implicated_candidates;";
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var now = _clock.GetUtcNow();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var candidate = reader.GetString(1);
                if (IsOwnChangeImplication(candidate) || ReadGuard(reader.GetString(2), now).GuardSince is not null)
                    keys.Add($"{reader.GetString(0)}:{candidate}");
            }
        }
        ReadRenewals(connection, "implication", keys, now);
        return keys;
    }

    public void SuppressPair(string pairFingerprint, string trainId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(trainId);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT created_at FROM merge_train_pair_suppressions WHERE pair_fingerprint=$pair;";
        command.Parameters.AddWithValue("$pair", pairFingerprint);
        var now = _clock.GetUtcNow();
        var since = command.ExecuteScalar() as string;
        var guard = since is null ? new(Stage.Absent) : ReadGuard(since, now);
        if (since is not null && guard.GuardSince is null)
            guard = ReadRenewal(connection, transaction, "pair", pairFingerprint, now);
        var decision = Apply(guard, new GuardAdded(), now);
        if (decision.Result == Result.Applied)
        {
            if (since is null)
                Persistence.SuppressPair(connection, transaction, pairFingerprint, trainId, decision.State.GuardSince!.Value);
            else
                Persistence.RenewGuard(connection, transaction, "pair", pairFingerprint, "", trainId, decision.State.GuardSince!.Value);
        }
        transaction.Commit();
    }

    public IReadOnlySet<string> ReadSuppressedPairs()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT pair_fingerprint, created_at FROM merge_train_pair_suppressions;";
        var pairs = new HashSet<string>(StringComparer.Ordinal);
        var now = _clock.GetUtcNow();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (ReadGuard(reader.GetString(1), now).GuardSince is not null)
                    pairs.Add(reader.GetString(0));
            }
        }
        ReadRenewals(connection, "pair", pairs, now);
        return pairs;
    }

    private static State ReadGuard(string since, DateTimeOffset now) =>
        Apply(new(Stage.Absent, GuardSince: DateTimeOffset.Parse(since, System.Globalization.CultureInfo.InvariantCulture)),
            new GuardRead(), now).State;

    private static State ReadRenewal(SqliteConnection connection, SqliteTransaction transaction,
        string kind, string key, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT recorded_at FROM merge_train_guard_renewals
            WHERE kind=$kind AND guard_key=$key ORDER BY recorded_at DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() is string since ? ReadGuard(since, now) : new(Stage.Absent);
    }

    private void ReadRenewals(SqliteConnection connection, string kind, HashSet<string> keys,
        DateTimeOffset now)
    {
        if (!_hasGuardRenewals) return;
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT guard_key, MAX(recorded_at) FROM merge_train_guard_renewals
            WHERE kind=$kind GROUP BY guard_key;
            """;
        command.Parameters.AddWithValue("$kind", kind);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (ReadGuard(reader.GetString(1), now).GuardSince is not null)
                keys.Add(reader.GetString(0));
        }
    }

    public void RecordEjections(string trainAttemptId, IReadOnlyList<MergeTrainEjection> ejections)
    {
        if (ejections.Count == 0) return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var ejection in ejections)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO merge_train_ejections(
                    train_attempt_id, goal_id, reason, conflict_paths_json, detail, recorded_at)
                VALUES($attempt, $goal, $reason, $paths, $detail, $recorded);
                """;
            command.Parameters.AddWithValue("$attempt", trainAttemptId);
            command.Parameters.AddWithValue("$goal", ejection.GoalId.Value);
            command.Parameters.AddWithValue("$reason", ejection.Reason.ToString());
            command.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(ejection.ConflictPaths, JsonOptions));
            command.Parameters.AddWithValue("$detail", ejection.Detail);
            command.Parameters.AddWithValue("$recorded", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public IReadOnlyList<MergeTrainEjection> ReadAttemptEjections(string trainAttemptId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT goal_id, reason, conflict_paths_json, detail FROM merge_train_ejections
            WHERE train_attempt_id=$attempt ORDER BY ejection_id;
            """;
        command.Parameters.AddWithValue("$attempt", trainAttemptId);
        using var reader = command.ExecuteReader();
        var ejections = new List<MergeTrainEjection>();
        while (reader.Read())
        {
            if (!Enum.TryParse<MergeTrainEjectionReason>(reader.GetString(1), out var reason) ||
                !Enum.IsDefined(reason)) continue;
            ejections.Add(new(new GoalId(reader.GetString(0)), reason,
                JsonSerializer.Deserialize<string[]>(reader.GetString(2), JsonOptions) ?? [], reader.GetString(3)));
        }
        return ejections;
    }

    public void PrepareLanding(MergeTrainReceipt receipt, string commitRevision, string? priorIntegrationRevision)
    {
        var decision = DecideLandingPreparation(receipt, commitRevision, priorIntegrationRevision);
        if (!decision.LandingEligible && decision.Result != Result.Replay)
            throw new InvalidOperationException(decision.Reason);
    }

    internal Decision DecideLandingPreparation(MergeTrainReceipt receipt, string commitRevision, string? priorIntegrationRevision)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!receipt.HasAuthoritativeLandingEvidence)
        {
            throw new InvalidOperationException("Merge train landing cannot be prepared without authoritative gate evidence.");
        }
        var commit = MergeTrainMemberBinding.NormalizeRevision(commitRevision, nameof(commitRevision));
        var prior = string.IsNullOrWhiteSpace(priorIntegrationRevision)
            ? null
            : MergeTrainMemberBinding.NormalizeRevision(priorIntegrationRevision, nameof(priorIntegrationRevision));
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var train = receipt.Identity.Value;
        var dto = ReadReceipt(connection, train, transaction);
        var now = _clock.GetUtcNow();
        var state = ReadState(connection, transaction, train, dto);
        var decision = Apply(state, new Prepare(GenerationOf(receipt), new(commit, prior, now),
            dto is not null && FromDto(dto).HasAuthoritativeLandingEvidence), now);
        if (decision.LandingEligible)
            Persistence.PrepareLanding(connection, transaction, train, receipt.ReceiptId, decision.State.Intent!);
        else if (decision.Invalidation is not null)
            WriteDisposition(connection, transaction, train, dto!, decision, now);
        transaction.Commit();
        return decision;
    }

    public IReadOnlyList<MergeTrainCoverage> FinalizeLanding(string trainId, string receiptId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var dto = ReadReceipt(connection, trainId, transaction);
        var receipt = dto is { Invalidation: null } ? FromDto(dto) :
            throw new InvalidOperationException("Merge train receipt is missing.");
        if (!receipt.ReceiptId.Equals(receiptId, StringComparison.Ordinal) || !receipt.HasAuthoritativeLandingEvidence)
        {
            throw new InvalidOperationException("Merge train landing finalization requires its exact authoritative receipt.");
        }
        if (ReadState(connection, transaction, trainId, dto).Stage != Stage.Prepared)
        {
            throw new InvalidOperationException("Merge train prepared landing was not present exactly once.");
        }
        return LandingCoverage(receipt);
    }

    private static IReadOnlyList<MergeTrainCoverage> LandingCoverage(MergeTrainReceipt receipt) =>
        receipt.Identity.Members
            .Select(member => new MergeTrainCoverage(member.GoalId, receipt.Identity.Value, receipt.ReceiptId, Landed: true))
            .ToArray();

    internal string? ReadPreparedCommitForReplay(MergeTrainReceipt receipt)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var train = receipt.Identity.Value;
        var state = ReadState(connection, transaction, train, ReadReceipt(connection, train, transaction));
        return state.Stage == Stage.Prepared && state.Generation == GenerationOf(receipt) ? state.Intent?.Commit : null;
    }

    internal IDisposable? TryLockPreparedRefUpdate(MergeTrainReceipt receipt, string commit, string? prior)
    {
        var connection = Open();
        SqliteTransaction? transaction = null;
        try
        {
            transaction = connection.BeginTransaction(deferred: false);
            var train = receipt.Identity.Value;
            var dto = ReadReceipt(connection, train, transaction);
            var decision = Apply(ReadState(connection, transaction, train, dto),
                new UsePreparedIntent(GenerationOf(receipt), commit, prior,
                    dto is not null && FromDto(dto).HasAuthoritativeLandingEvidence), _clock.GetUtcNow());
            if (decision.LandingEligible)
                return new PreparedRefLock(connection, transaction);
        }
        catch
        {
            transaction?.Dispose();
            connection.Dispose();
            throw;
        }
        transaction?.Dispose();
        connection.Dispose();
        return null;
    }

    private sealed class PreparedRefLock(SqliteConnection connection, SqliteTransaction transaction) : IDisposable
    {
        public void Dispose()
        {
            try { transaction.Dispose(); }
            finally { connection.Dispose(); }
        }
    }

    public IReadOnlyList<MergeTrainLandingRecovery> RecoverPreparedLandings(string executionDirectory, string integrationBranch) =>
        RecoverPreparedLandings(executionDirectory, integrationBranch, null);

    internal IReadOnlyList<MergeTrainLandingRecovery> RecoverPreparedLandings(
        string executionDirectory, string integrationBranch, string? stagingBranch, Action<string>? reportEscalation = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionDirectory);
        var prepared = new List<string>();
        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT train_id
                FROM merge_train_landings WHERE state='prepared' ORDER BY train_id;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                prepared.Add(reader.GetString(0));
            }
        }

        var recovered = new List<MergeTrainLandingRecovery>();
        foreach (var train in prepared)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var dto = ReadReceipt(connection, train, transaction);
            var state = ReadState(connection, transaction, train, dto);
            if (state is not { Stage: Stage.Prepared, Intent: { } intent }) continue;
            var receipt = FromDto(dto!);
            var now = _clock.GetUtcNow();
            var main = ReadRecoveryRef(executionDirectory, integrationBranch);
            int? ancestry = main.Revision is null ? null :
                GitCli.Run(executionDirectory, "merge-base", "--is-ancestor", intent.Commit, main.Revision).ExitCode;
            var reachable = ancestry == 0 && receipt.HasAuthoritativeLandingEvidence;
            var safeToAbandon = false;
            if (ancestry == 1 && stagingBranch is not null && now - intent.PreparedAt >= PreparedRecoveryBudget)
            {
                var staging = ReadRecoveryRef(executionDirectory, stagingBranch);
                safeToAbandon = staging.Read && staging.Revision == intent.Prior;
            }
            var decision = Apply(state, new Recover(reachable, safeToAbandon), now);
            if (decision.Result == Result.Applied)
            {
                WriteDisposition(connection, transaction, train, dto!, decision, now);
                if (decision.State.Stage == Stage.Invalidated)
                    Persistence.RemoveAbandonedIntent(connection, transaction, train, receipt.ReceiptId);
            }
            transaction.Commit();
            if (decision is { Result: Result.Applied, State.Stage: Stage.RecoveryEscalated })
                reportEscalation?.Invoke(FormatRecoveryEscalation(receipt, decision));
            if (decision.RecoveryConfirmed)
                recovered.Add(new(receipt, intent.Commit, LandingCoverage(receipt)));
        }
        return recovered;
    }

    private static (bool Read, string? Revision) ReadRecoveryRef(string directory, string branch)
    {
        var reference = $"refs/heads/{branch}";
        var head = GitCli.Run(directory, "for-each-ref", "--format=%(refname) %(objectname)", reference);
        if (head.ExitCode != 0) return (false, null);
        var line = head.Output.Split('\n', StringSplitOptions.TrimEntries)
            .FirstOrDefault(value => value.StartsWith(reference + " ", StringComparison.Ordinal));
        return (true, line?[(reference.Length + 1)..]);
    }

    internal string? RecordBlockedRecovery(MergeTrainLandingRecovery recovery, string detail)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var train = recovery.Receipt.Identity.Value;
        var dto = ReadReceipt(connection, train, transaction);
        var state = ReadState(connection, transaction, train, dto);
        if (state.Generation != GenerationOf(recovery.Receipt) || state.Intent?.Commit != recovery.CommitRevision)
            return null;
        var now = _clock.GetUtcNow();
        var decision = Apply(state, new RecoveryBlocked(detail), now);
        WriteDisposition(connection, transaction, train, dto!, decision, now);
        transaction.Commit();
        return decision.Result == Result.Applied ? FormatRecoveryEscalation(recovery.Receipt, decision) : null;
    }

    private static string FormatRecoveryEscalation(MergeTrainReceipt receipt, Decision decision) =>
        $"MERGE_TRAIN_RECOVERY_ESCALATED train={receipt.Identity.Value} receipt={receipt.ReceiptId} detail={decision.Reason}";

    public void CompleteLandingEffects(string trainId, string receiptId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _clock.GetUtcNow();
        var dto = ReadReceipt(connection, trainId, transaction);
        var decision = Apply(ReadState(connection, transaction, trainId, dto), new EffectsApplied(receiptId), now);
        if (decision.Result == Result.Rejected || (decision.Result == Result.Applied &&
            Persistence.CompleteLanding(connection, transaction, trainId, receiptId, now) != 1))
        {
            throw new InvalidOperationException("Merge train landing effects were not finalized exactly once.");
        }
        transaction.Commit();
    }

    public string? ReadBisectionOutcome(string receiptId, string trainId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT result_json FROM merge_train_bisection_outcomes WHERE receipt_id=$receipt AND train_id=$train";
        command.Parameters.AddWithValue("$receipt", receiptId);
        command.Parameters.AddWithValue("$train", trainId);
        return command.ExecuteScalar() as string;
    }

    // Keep the first completed outcome when child/parent receipt replays overlap.
    public string SaveBisectionOutcome(string receiptId, string trainId, string resultJson)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO merge_train_bisection_outcomes(receipt_id, train_id, result_json) VALUES($receipt, $train, $result)";
        command.Parameters.AddWithValue("$receipt", receiptId);
        command.Parameters.AddWithValue("$train", trainId);
        command.Parameters.AddWithValue("$result", resultJson);
        command.ExecuteNonQuery();
        return ReadBisectionOutcome(receiptId, trainId)
            ?? throw new InvalidOperationException("Stored bisection outcome belongs to a different train.");
    }

    public PassedPairReservationStreak ReadReservationStreak(GoalId goal)
    {
        using var connection = Open();
        return PassedPairReservationStreakTable.Read(connection, goal);
    }

    public PassedPairReservationStreakTable? ReservationStreakWriter => _readOnly ? null : new(Open, _clock);

    private SqliteConnection Open() => OpenConnection(_databasePath, _readOnly);

    private static SqliteConnection OpenConnection(string dbPath, bool readOnly) => SqliteStoreConnectionPolicy.Open(
        dbPath, readOnly, SqliteStoreDurability.PreserveDefaults, foreignKeys: true,
        operationTag: "MergeTrainAcceptanceStore.OpenConnection", busyTimeoutMilliseconds: 5_000,
        cacheMode: readOnly ? SqliteCacheMode.Default : SqliteCacheMode.Shared);

    private MergeTrainReceipt CaptureEvidence(MergeTrainReceipt receipt, bool freshGeneration)
    {
        var evidenceDirectory = Path.Combine(
            Path.GetDirectoryName(_databasePath)!,
            "merge-train-evidence",
            receipt.Identity.Value);
        if (freshGeneration)
            evidenceDirectory = Path.Combine(evidenceDirectory, $"{receipt.CompletedAt.UtcTicks}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(evidenceDirectory);
        var artifacts = new List<AcceptanceCohortEvidenceArtifact>();
        var trxPaths = new List<string>();
        // The index prefix must sort like the number, so pad to the widest index: D2 put "100-" before "11-".
        var indexWidth = Math.Max(2, (receipt.GateTestResultPaths.Count - 1).ToString(CultureInfo.InvariantCulture).Length);
        foreach (var source in receipt.GateTestResultPaths.Order(StringComparer.OrdinalIgnoreCase))
        {
            var index = trxPaths.Count.ToString("D" + indexWidth.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            var target = Path.Combine(evidenceDirectory, $"{index}-{Path.GetFileName(source)}");
            File.Copy(source, target);
            trxPaths.Add(Path.GetFullPath(target));
            artifacts.Add(Artifact("trx", target));
        }
        var verdictPath = Path.Combine(evidenceDirectory, "gate-verdict.json");
        File.WriteAllText(verdictPath, JsonSerializer.Serialize(new
        {
            receipt.Identity.Value,
            MemberGoalIds = receipt.Identity.Members.Select(member => member.GoalId.Value)
                .Concat((receipt.Recheck?.TrainAttemptId ?? receipt.GateAttemptId) is { } attemptId
                    ? ReadAttemptEjections(attemptId).Select(ejection => ejection.GoalId.Value) : [])
                .Distinct(StringComparer.Ordinal).ToArray(),
            receipt.Outcome,
            receipt.GateExitCode,
            receipt.CompletedAt,
            receipt.FailedChecks,
            receipt.FailedCheckEvidence
        }, JsonOptions));
        artifacts.Add(Artifact("gate-verdict", verdictPath));
        for (var index = 0; index < receipt.HungLaneEvidencePayloads.Count; index++)
        {
            var target = Path.Combine(evidenceDirectory, $"hung-lane-{index:D4}.json");
            try
            {
                File.WriteAllText(target, receipt.HungLaneEvidencePayloads[index]);
                artifacts.Add(Artifact(MergeTrainReceipt.HungLaneArtifactKind, target));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A second write failure propagates through the normal receipt save path.
                File.WriteAllText(target, JsonSerializer.Serialize(new
                {
                    version = 1, retentionUnavailableReason = "artifact-write-failed", detail = ex.GetType().Name
                }));
                artifacts.Add(Artifact(MergeTrainReceipt.HungLaneArtifactKind, target));
            }
        }
        return receipt with
        {
            GateTestResultPaths = trxPaths.ToArray(), GateEvidenceArtifacts = artifacts.ToArray(), HungLaneEvidencePayloads = []
        };
    }

    private static AcceptanceCohortEvidenceArtifact Artifact(string kind, string path)
    {
        var fullPath = Path.GetFullPath(path);
        using var stream = File.OpenRead(fullPath);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
        return new AcceptanceCohortEvidenceArtifact(kind, fullPath, hash, new FileInfo(fullPath).Length);
    }

    private static ReceiptDto ToDto(MergeTrainReceipt receipt) => new(
        receipt.ReceiptId,
        receipt.Identity.Members.ToArray(),
        receipt.Identity.ObservedMainRevision,
        receipt.Identity.TrainTreeRevision,
        receipt.Identity.ManifestIdentity,
        receipt.Outcome,
        receipt.CompletedAt,
        receipt.GateElapsedMilliseconds,
        receipt.FailedChecks.ToArray(),
        receipt.GateExitCode,
        receipt.GateTestResultPaths.ToArray(),
        receipt.GateEvidenceArtifacts.ToArray(),
        receipt.ValidForLanding,
        receipt.Recheck,
        receipt.GateAttemptId,
        receipt.FailedCheckEvidence,
        receipt.GateLanePlanPath,
        InfrastructureReasonCode: receipt.InfrastructureReasonCode,
        InfrastructureDetail: receipt.InfrastructureDetail);

    private static MergeTrainReceipt FromDto(ReceiptDto dto) => new MergeTrainReceipt(
        dto.ReceiptId,
        MergeTrainIdentity.Create(dto.Members, dto.ObservedMainRevision, dto.TrainTreeRevision, dto.ManifestIdentity),
        dto.Outcome,
        dto.CompletedAt,
        dto.GateElapsedMilliseconds,
        dto.FailedChecks,
        dto.GateExitCode,
        dto.GateTestResultPaths,
        dto.ValidForLanding)
        { GateEvidenceArtifacts = dto.GateEvidenceArtifacts, Recheck = dto.Recheck, GateAttemptId = dto.GateAttemptId,
            FailedCheckEvidence = dto.FailedCheckEvidence, GateLanePlanPath = dto.GateLanePlanPath,
            InfrastructureReasonCode = dto.InfrastructureReasonCode, InfrastructureDetail = dto.InfrastructureDetail };

    private sealed record ReceiptDto(
        string ReceiptId,
        IReadOnlyList<MergeTrainMemberBinding> Members,
        string ObservedMainRevision,
        string TrainTreeRevision,
        string ManifestIdentity,
        MergeTrainGateOutcome Outcome,
        DateTimeOffset CompletedAt,
        long GateElapsedMilliseconds,
        IReadOnlyList<string> FailedChecks,
        int? GateExitCode,
        IReadOnlyList<string> GateTestResultPaths,
        IReadOnlyList<AcceptanceCohortEvidenceArtifact> GateEvidenceArtifacts,
        bool ValidForLanding,
        MergeTrainRecheckProvenance? Recheck = null,
        string? GateAttemptId = null,
        IReadOnlyList<MergeTrainFailedCheckEvidence>? FailedCheckEvidence = null,
        string? GateLanePlanPath = null,
        InvalidationDto? Invalidation = null,
        Wait? Wait = null,
        string? RecoveryEscalation = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [property: JsonConverter(typeof(OptionalDiagnosticStringConverter))]
        string? InfrastructureReasonCode = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [property: JsonConverter(typeof(OptionalDiagnosticStringConverter))]
        string? InfrastructureDetail = null);

    private sealed class OptionalDiagnosticStringConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String) return reader.GetString();
            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    private sealed record InvalidationDto(string Reason, string Detail, DateTimeOffset InvalidatedAt);
}
