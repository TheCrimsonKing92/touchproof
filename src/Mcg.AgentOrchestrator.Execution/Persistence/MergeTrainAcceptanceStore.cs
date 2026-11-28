using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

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
    private readonly string _databasePath;
    private readonly bool _readOnly;

    public MergeTrainAcceptanceStore(string databasePath) : this(databasePath, readOnly: false)
    {
        Setup(_databasePath);
    }

    private MergeTrainAcceptanceStore(string databasePath, bool readOnly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
        _readOnly = readOnly;
    }

    public static MergeTrainAcceptanceStore OpenReadOnly(string dbPath)
    {
        if (!File.Exists(dbPath))
            throw SchemaSetupRequired(dbPath, StoreSchemaState.Missing);

        var store = new MergeTrainAcceptanceStore(dbPath, readOnly: true);
        using var connection = store.Open();
        var state = StoreSchemaVersions.Verify(connection, StoreSchemaRegistry.MergeTrainAcceptance);
        if (state != StoreSchemaState.Current)
            throw StoreSchemaDiagnostics.WithCompatibility(SchemaSetupRequired(dbPath, state), state,
                connection, StoreSchemaRegistry.MergeTrainAcceptance, dbPath);
        return store;
    }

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
                CREATE TABLE IF NOT EXISTS merge_train_bisection_outcomes(
                    receipt_id TEXT PRIMARY KEY,
                    train_id TEXT NOT NULL,
                    result_json TEXT NOT NULL);
                """;
            command.ExecuteNonQuery();
            EnsureMemberIndex(connection, transaction);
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
                WriteReceiptMembers(connection, transaction, row.TrainId, dto.Members);
            }
        }
    }

    private static void WriteReceiptMembers(
        SqliteConnection connection, SqliteTransaction transaction,
        string trainId, IReadOnlyList<MergeTrainMemberBinding> members)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO merge_train_receipt_members(goal_id, train_id)
            SELECT $goal, train_id FROM merge_train_receipts WHERE train_id=$train;
            """;
        command.Parameters.AddWithValue("$train", trainId);
        var goalParameter = command.Parameters.Add("$goal", SqliteType.Text);
        foreach (var goal in members.Select(member => member?.GoalId?.Value)
                     .Where(goal => !string.IsNullOrWhiteSpace(goal)).Distinct(StringComparer.Ordinal))
        {
            goalParameter.Value = goal!;
            command.ExecuteNonQuery();
        }
    }

    public MergeTrainReceipt SaveGateReceipt(MergeTrainReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var existing = ReadReceipt(connection, receipt.Identity.Value, transaction);
        if (existing is { Invalidation: null })
        {
            transaction.Commit();
            return FromDto(existing);
        }
        if ((receipt.Outcome == MergeTrainGateOutcome.Passed || receipt.ValidForLanding) &&
            (receipt.GateExitCode != 0 || !AcceptanceCohortGateEvidence.HasCoherentTrxEvidence(receipt.GateTestResultPaths)))
        {
            throw new ArgumentException(
                "A passing merge train receipt requires exit code zero and coherent TRX evidence.",
                nameof(receipt));
        }
        receipt = CaptureEvidence(receipt, overwrite: existing?.Invalidation is not null);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO merge_train_receipts(train_id, receipt_id, payload_json)
            VALUES($train, $receipt, $payload)
            ON CONFLICT(train_id) DO UPDATE SET receipt_id=excluded.receipt_id, payload_json=excluded.payload_json;
            """;
        command.Parameters.AddWithValue("$train", receipt.Identity.Value);
        command.Parameters.AddWithValue("$receipt", receipt.ReceiptId);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(ToDto(receipt), JsonOptions));
        command.ExecuteNonQuery();
        WriteReceiptMembers(connection, transaction, receipt.Identity.Value, receipt.Identity.Members);
        transaction.Commit();
        return receipt;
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
        if (dto.Invalidation is null)
        {
            dto = dto with
            {
                Invalidation = new(reason.ToString(), detail.Length <= 1024 ? detail : detail[..1024], DateTimeOffset.UtcNow)
            };
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE merge_train_receipts SET payload_json=$payload WHERE train_id=$train;";
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(dto, JsonOptions));
            command.Parameters.AddWithValue("$train", trainId);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return FromDto(dto);
    }

    public MergeTrainReceipt? TryReadReceipt(string trainId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trainId);
        using var connection = Open();
        var dto = ReadReceipt(connection, trainId);
        return dto is { Invalidation: null } ? FromDto(dto) : null;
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
        return payload is null
            ? null
            : JsonSerializer.Deserialize<ReceiptDto>(payload, JsonOptions)
                ?? throw new JsonException("Malformed train receipt payload.");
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

    public IReadOnlyList<MergeTrainReceipt> ReadPassedReceiptsForGoal(GoalId goalId)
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
            var dto = JsonSerializer.Deserialize<ReceiptDto>(reader.GetString(0), JsonOptions)!;
            if (dto.Invalidation is not null) continue;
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

    public void RecordTrainImplicatedCandidate(
        GoalId goalId, string candidateRevision, string trainId, string observedMainRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(trainId);
        ArgumentException.ThrowIfNullOrWhiteSpace(observedMainRevision);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO merge_train_implicated_candidates
                (goal_id, candidate_revision, train_id, observed_main_revision, recorded_at)
            VALUES($goal, $candidate, $train, $main, $at);
            """;
        command.Parameters.AddWithValue("$goal", goalId.Value);
        command.Parameters.AddWithValue("$candidate", candidateRevision);
        command.Parameters.AddWithValue("$train", trainId);
        command.Parameters.AddWithValue("$main", observedMainRevision);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlySet<string> ReadTrainImplicatedCandidateKeys()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT goal_id, candidate_revision FROM merge_train_implicated_candidates;";
        using var reader = command.ExecuteReader();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) keys.Add($"{reader.GetString(0)}:{reader.GetString(1)}");
        return keys;
    }

    public void SuppressPair(string pairFingerprint, string trainId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(trainId);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO merge_train_pair_suppressions(pair_fingerprint, train_id, created_at)
            VALUES($pair, $train, $at);
            """;
        command.Parameters.AddWithValue("$pair", pairFingerprint);
        command.Parameters.AddWithValue("$train", trainId);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlySet<string> ReadSuppressedPairs()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT pair_fingerprint FROM merge_train_pair_suppressions;";
        using var reader = command.ExecuteReader();
        var pairs = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) pairs.Add(reader.GetString(0));
        return pairs;
    }

    public void RecordEjections(string trainAttemptId, IReadOnlyList<MergeTrainEjection> ejections)
    {
        if (ejections.Count == 0) return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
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
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO merge_train_landings(
                train_id, receipt_id, commit_revision, prior_integration_revision, state, updated_at)
            VALUES($train, $receipt, $commit, $prior, 'prepared', $updated)
            ON CONFLICT(train_id) DO UPDATE SET
                receipt_id=excluded.receipt_id,
                commit_revision=excluded.commit_revision,
                prior_integration_revision=excluded.prior_integration_revision,
                state='prepared',
                updated_at=excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$train", receipt.Identity.Value);
        command.Parameters.AddWithValue("$receipt", receipt.ReceiptId);
        command.Parameters.AddWithValue("$commit", commit);
        command.Parameters.AddWithValue("$prior", (object?)prior ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<MergeTrainCoverage> FinalizeLanding(string trainId, string receiptId)
    {
        var receipt = TryReadReceipt(trainId) ?? throw new InvalidOperationException("Merge train receipt is missing.");
        if (!receipt.ReceiptId.Equals(receiptId, StringComparison.Ordinal) || !receipt.HasAuthoritativeLandingEvidence)
        {
            throw new InvalidOperationException("Merge train landing finalization requires its exact authoritative receipt.");
        }
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM merge_train_landings
            WHERE train_id=$train AND receipt_id=$receipt AND state='prepared';
            """;
        command.Parameters.AddWithValue("$train", trainId);
        command.Parameters.AddWithValue("$receipt", receiptId);
        if (Convert.ToInt32(command.ExecuteScalar()) != 1)
        {
            throw new InvalidOperationException("Merge train prepared landing was not present exactly once.");
        }
        return receipt.Identity.Members
            .Select(member => new MergeTrainCoverage(member.GoalId, trainId, receiptId, Landed: true))
            .ToArray();
    }

    public IReadOnlyList<MergeTrainLandingRecovery> RecoverPreparedLandings(string executionDirectory, string integrationBranch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionDirectory);
        var prepared = new List<(string TrainId, string ReceiptId, string Commit)>();
        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT train_id, receipt_id, commit_revision
                FROM merge_train_landings WHERE state='prepared' ORDER BY train_id;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                prepared.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        var recovered = new List<MergeTrainLandingRecovery>();
        foreach (var intent in prepared)
        {
            var receipt = TryReadReceipt(intent.TrainId);
            if (receipt is null ||
                !receipt.ReceiptId.Equals(intent.ReceiptId, StringComparison.Ordinal) ||
                !receipt.HasAuthoritativeLandingEvidence ||
                GitCli.Run(
                    executionDirectory,
                    "merge-base", "--is-ancestor", intent.Commit, $"refs/heads/{integrationBranch}").ExitCode != 0)
            {
                continue;
            }

            recovered.Add(new MergeTrainLandingRecovery(
                receipt,
                intent.Commit,
                FinalizeLanding(intent.TrainId, intent.ReceiptId)));
        }
        return recovered;
    }

    public void CompleteLandingEffects(string trainId, string receiptId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE merge_train_landings SET state='finalized', updated_at=$updated
            WHERE train_id=$train AND receipt_id=$receipt AND state='prepared';
            """;
        command.Parameters.AddWithValue("$train", trainId);
        command.Parameters.AddWithValue("$receipt", receiptId);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        if (command.ExecuteNonQuery() != 1)
        {
            throw new InvalidOperationException("Merge train landing effects were not finalized exactly once.");
        }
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

    private SqliteConnection Open() => OpenConnection(_databasePath, _readOnly);

    private static SqliteConnection OpenConnection(string dbPath, bool readOnly)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = readOnly ? SqliteCacheMode.Default : SqliteCacheMode.Shared,
            Pooling = false
        }.ConnectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private MergeTrainReceipt CaptureEvidence(MergeTrainReceipt receipt, bool overwrite)
    {
        var evidenceDirectory = Path.Combine(
            Path.GetDirectoryName(_databasePath)!,
            "merge-train-evidence",
            receipt.Identity.Value);
        Directory.CreateDirectory(evidenceDirectory);
        var artifacts = new List<AcceptanceCohortEvidenceArtifact>();
        var trxPaths = new List<string>();
        foreach (var source in receipt.GateTestResultPaths.Order(StringComparer.OrdinalIgnoreCase))
        {
            var target = Path.Combine(evidenceDirectory, $"{trxPaths.Count:D2}-{Path.GetFileName(source)}");
            File.Copy(source, target, overwrite);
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
        return receipt with { GateTestResultPaths = trxPaths.ToArray(), GateEvidenceArtifacts = artifacts.ToArray() };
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
        receipt.GateLanePlanPath);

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
            FailedCheckEvidence = dto.FailedCheckEvidence, GateLanePlanPath = dto.GateLanePlanPath };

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
        InvalidationDto? Invalidation = null);

    private sealed record InvalidationDto(string Reason, string Detail, DateTimeOffset InvalidatedAt);
}
