using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static class StateDbMigrations
{
    internal sealed record Migration(
        int Number,
        string Name,
        StateSchemaCompatibility Compatibility,
        Action<SqliteConnection> Apply);

    private sealed record MigrationDefinition(
        int Number,
        string Name,
        StateSchemaCompatibility Compatibility,
        Action<SqliteOrchestratorStateRepository, SqliteConnection> Apply)
    {
        internal MigrationDefinition(int number, string name, StateSchemaCompatibility compatibility,
            Action<SqliteConnection> apply)
            : this(number, name, compatibility, (_, connection) => apply(connection))
        {
        }
    }

    internal const string StoreName = "state-migrations";
    private const int CurrentMigrationNumber = 18;
    private const int FirstSupportedReaderVersion = 1;
    private const string MinimumReaderKey = "min_compatible_reader_version";

    public static StoreSetupPlanEntry Plan(string dbPath) => Plan(dbPath, CurrentMigrationNumber);

    internal static StoreSetupPlanEntry Plan(string dbPath, int runtimeMigrationNumber)
    {
        StoreSetupRunner.WorkspacePathGuard(dbPath);
        if (!StoreSetupRunner.TargetExists(dbPath)) return CreatePlan(dbPath, null, runtimeMigrationNumber);
        using var snapshot = new StoreInspectionSnapshot(dbPath);
        var version = ReadPlannedVersion(snapshot.Connection, dbPath, runtimeMigrationNumber, out _);
        if (version == runtimeMigrationNumber && !string.Equals(snapshot.ReadJournalMode(), "wal", StringComparison.OrdinalIgnoreCase))
            // The synthetic version gap requests journal repair and has no pending migration declaration.
            return new(StoreName, dbPath, runtimeMigrationNumber - 1, runtimeMigrationNumber);
        return CreatePlan(dbPath, version, runtimeMigrationNumber);
    }

    private static StoreSetupPlanEntry CreatePlan(string dbPath, int? recorded, int required) =>
        new(StoreName, dbPath, recorded, required)
        {
            PendingSteps = DeclaredSteps
                .Where(step => step.Number > (recorded ?? 0) && step.Number <= required)
                .Select(step => new StoreSetupPendingStep(step.Number, step.Compatibility?.Kind switch
                {
                    StateSchemaCompatibilityKind.Expand => StoreSetupPendingStep.Expand,
                    StateSchemaCompatibilityKind.Breaking => StoreSetupPendingStep.Breaking,
                    _ => StoreSetupPendingStep.Unknown
                })).ToArray()
        };

    internal static StateSchemaCompatibilityKind ClassifyPendingStateSteps(StoreSetupPlanEntry plan) =>
        plan.StoreName == StoreName && plan.RequiresMigration && plan.IsAdditive &&
        plan.PendingSteps!.All(pending => DeclaredSteps.Any(step =>
            step.Number == pending.Number && step.Compatibility?.Kind == StateSchemaCompatibilityKind.Expand))
            ? StateSchemaCompatibilityKind.Expand
            : StateSchemaCompatibilityKind.Breaking;

    private static int? ReadPlannedVersion(
        SqliteConnection connection, string dbPath, int runtimeMigrationNumber, out int maximum)
    {
        var hasMeta = TableExists(connection, "meta");
        if (hasMeta)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM meta WHERE key = 'schema_version'";
            var stored = command.ExecuteScalar()?.ToString();
            if (stored is not null && (!int.TryParse(stored, NumberStyles.None, CultureInfo.InvariantCulture, out var coreVersion) ||
                coreVersion > int.Parse(SqliteOrchestratorStateRepository.CurrentSchemaVersion, CultureInfo.InvariantCulture)))
                throw new InvalidOperationException($"State store '{dbPath}' records incompatible core schema version {stored}; runtime supports {SqliteOrchestratorStateRepository.CurrentSchemaVersion}. Use a compatible runtime or independently verified recovery; older setup cannot repair this schema.");
        }

        maximum = 0;
        if (!TableExists(connection, "schema_migrations"))
            return null;

        var history = ReadHistory(connection, runtimeMigrationNumber);
        maximum = history.Maximum;
        if (history.HasGaps)
            throw new InvalidOperationException($"State migration history has gaps: {dbPath}.");
        if (maximum <= runtimeMigrationNumber || !hasMeta)
            return maximum;
        if (!TryReadMinimumReaderVersion(connection, maximum, out var minimum))
            throw new InvalidOperationException($"State store '{dbPath}' records an invalid {MinimumReaderKey}.");

        // Existing setup consumers use equality to represent an already usable store.
        return minimum <= runtimeMigrationNumber ? runtimeMigrationNumber : maximum;
    }

    /// <summary>
    /// Reports whether the published state store is current for this reader.
    /// This probe is read-only; callers that observe <see langword="false"/> must acquire
    /// explicit migration authority before calling <see cref="EnsureUpToDate(string)"/>.
    /// </summary>
    public static bool IsUpToDate(string dbPath) => IsUpToDate(dbPath, CurrentMigrationNumber);

    internal static bool IsUpToDate(string dbPath, int runtimeMigrationNumber)
    {
        StoreSetupRunner.WorkspacePathGuard(dbPath);
        if (!StoreSetupRunner.TargetExists(dbPath))
            return false;

        using var connection = StateDbConnectionFactory.Open(
            dbPath,
            StateDbConnectionProfile.MigrationProbeRead);
        if (!StateDbConnectionFactory.ReadJournalMode(connection)
            .Equals("wal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Read the history and its compatibility metadata from the same SQLite snapshot.
        ExecuteNonQuery(connection, "BEGIN", statementObserver: null);
        if (!TableExists(connection, "schema_migrations"))
            return false;

        var history = ReadHistory(connection, runtimeMigrationNumber);
        if (history.HasGaps || history.Maximum < runtimeMigrationNumber || !TableExists(connection, "meta"))
            return false;
        if (history.Maximum > runtimeMigrationNumber &&
            (!TryReadMinimumReaderVersion(connection, history.Maximum, out var minimum) || minimum > runtimeMigrationNumber))
            return false;

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = 'schema_version'";
        return string.Equals(command.ExecuteScalar()?.ToString(), SqliteOrchestratorStateRepository.CurrentSchemaVersion, StringComparison.Ordinal);
    }

    private static bool TableExists(SqliteConnection connection, string tableName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = $table";
        command.Parameters.AddWithValue("$table", tableName);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    private static (int Maximum, bool HasGaps) ReadHistory(SqliteConnection connection, int runtimeMigrationNumber)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(MAX(migration_number), 0), COUNT(*), COALESCE(MIN(migration_number), 0),
                   COUNT(*) FILTER (WHERE migration_number BETWEEN 1 AND $current)
            FROM schema_migrations
            """;
        command.Parameters.AddWithValue("$current", runtimeMigrationNumber);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("Could not read state migration history.");

        var maximum = checked((int)reader.GetInt64(0));
        var hasGaps = reader.GetInt64(3) != Math.Min(maximum, runtimeMigrationNumber) ||
            (maximum > runtimeMigrationNumber && (reader.GetInt64(1) != maximum || reader.GetInt64(2) != 1));
        return (maximum, hasGaps);
    }

    private static bool TryReadMinimumReaderVersion(SqliteConnection connection, int maximum, out int minimum)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = $key";
        command.Parameters.AddWithValue("$key", MinimumReaderKey);
        using var rows = command.ExecuteReader();
        minimum = maximum;
        if (!rows.Read())
            return true;
        if (rows.GetValue(0) is not string value ||
            !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out minimum) ||
            minimum < FirstSupportedReaderVersion || minimum > maximum)
            return false;
        return !rows.Read();
    }

    /// <summary>
    /// Reports whether the state store has published numbered migration history.
    /// This probe is read-only and distinguishes a stale established store from an
    /// absent or unpublished bootstrap candidate.
    /// </summary>
    internal static bool HasPublishedMigrations(string dbPath)
    {
        if (!File.Exists(dbPath))
            return false;

        using var connection = StateDbConnectionFactory.Open(
            dbPath,
            StateDbConnectionProfile.MigrationProbeRead);
        using var table = connection.CreateCommand();
        table.CommandText = """
            SELECT COUNT(*)
            FROM sqlite_schema
            WHERE type = 'table'
              AND name = 'schema_migrations'
            """;
        if (Convert.ToInt32(table.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
            return false;

        using var migrations = connection.CreateCommand();
        migrations.CommandText = "SELECT COUNT(*) FROM schema_migrations";
        return Convert.ToInt32(migrations.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>
    /// Applies numbered state-store migrations. The caller must hold conductor write
    /// authority, or own an isolated bootstrap database that has not been published yet.
    /// Repositories and worker/read processes must never call this implicitly.
    /// </summary>
    public static string EnsureUpToDate(string dbPath) =>
        EnsureUpToDate(dbPath, statementObserver: null, telemetryOptions: null);

    internal static string EnsureUpToDate(
        string dbPath,
        Action<string>? statementObserver,
        SqliteWriteTelemetryOptions? telemetryOptions) =>
        EnsureUpToDate(dbPath, statementObserver, telemetryOptions, []);

    internal static string EnsureUpToDate(
        string dbPath,
        Action<string>? statementObserver,
        SqliteWriteTelemetryOptions? telemetryOptions,
        IReadOnlyList<Migration> additionalSteps)
    {
        var runtimeMigrationNumber = CurrentMigrationNumber + additionalSteps.Count;
        StoreSetupRunner.RequireCompatible([Plan(dbPath, runtimeMigrationNumber)]);
        var repository = new SqliteOrchestratorStateRepository(
            dbPath,
            statementObserver,
            telemetryOptions);
        Migration[] migrations = [.. Steps(repository), .. additionalSteps];
        ValidateMigrationSequence(migrations, runtimeMigrationNumber);
        using var connection = StateDbConnectionFactory.Open(
            dbPath,
            StateDbConnectionProfile.ReadWrite,
            telemetryOptions?.BusyTimeoutMilliseconds,
            statementObserver);
        var journalMode = StateDbConnectionFactory.ReadJournalMode(connection, statementObserver);

        ExecuteNonQuery(connection, "BEGIN IMMEDIATE", statementObserver);
        try
        {
            var version = ReadPlannedVersion(connection, dbPath, runtimeMigrationNumber, out var maximum);
            StoreSetupRunner.RequireCompatible([new("state-migrations", dbPath, version, runtimeMigrationNumber)]);
            ExecuteNonQuery(connection, """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    migration_number INTEGER PRIMARY KEY,
                    name             TEXT NOT NULL,
                    applied_at       TEXT NOT NULL
                )
                """, statementObserver);

            // A legacy store's existing history sets its initial compatibility floor.
            if (maximum > 0)
                RecordMinimumReaderVersion(connection, maximum, raise: false, statementObserver);

            foreach (var migration in migrations)
            {
                var applied = IsApplied(connection, migration.Number);
                if (!applied)
                    migration.Apply(connection);

                // Older writers can still leave missing values after an Expand step is applied.
                foreach (var seed in migration.Compatibility.Seeds)
                    seed.Seed?.Invoke(connection);

                if (applied)
                    continue;

                // The first step creates meta on a fresh store.
                if (migration.Number == 1)
                    RecordMinimumReaderVersion(connection, FirstSupportedReaderVersion, raise: false, statementObserver);

                using var record = connection.CreateCommand();
                record.CommandText = """
                    INSERT INTO schema_migrations (migration_number, name, applied_at)
                    VALUES ($number, $name, $applied_at)
                    """;
                record.Parameters.AddWithValue("$number", migration.Number);
                record.Parameters.AddWithValue("$name", migration.Name);
                record.Parameters.AddWithValue(
                    "$applied_at",
                    DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                statementObserver?.Invoke(record.CommandText);
                record.ExecuteNonQuery();

                if (migration.Compatibility.Kind == StateSchemaCompatibilityKind.Breaking)
                    RecordMinimumReaderVersion(connection, migration.Number, raise: true, statementObserver);
            }

            ExecuteNonQuery(connection, "COMMIT", statementObserver);
            return journalMode;
        }
        catch
        {
            try
            {
                ExecuteNonQuery(connection, "ROLLBACK", statementObserver);
            }
            catch (SqliteException)
            {
            }

            throw;
        }
    }

    internal static Migration[] Steps(SqliteOrchestratorStateRepository repository) =>
        DeclaredSteps.Select(step => new Migration(step.Number, step.Name, step.Compatibility,
            connection => step.Apply(repository, connection))).ToArray();

    private static readonly MigrationDefinition[] DeclaredSteps =
    [
        new(1, "core-state-schema", StateSchemaCompatibility.Breaking("Seeds metadata and engineering practices."),
            (repository, connection) => repository.ApplyCoreSchemaMigration(connection)),
        new(2, "worktree-cleanup-state", StateSchemaCompatibility.Expand, ApplyCleanupStateSchema),
        new(3, "spawn-registry", StateSchemaCompatibility.Expand, ApplySpawnRegistrySchema),
        new(4, "backlog-intake-records", StateSchemaCompatibility.Expand, ApplyBacklogIntakeSchema),
        new(5, "model-fit-outcome-backfill", StateSchemaCompatibility.Breaking("Backfills existing model fit history with UPDATE."),
            (repository, connection) => repository.ApplyModelFitHistoryBackfillMigration(connection)),
        new(6, "spawn-registry-owner-identity", StateSchemaCompatibility.ExpandAddingColumns(
            StateSchemaColumnSeed.Unknowable("spawn_registry", "owner_process_id", "Legacy registrations stored the child PID and a logical owner ID only."),
            StateSchemaColumnSeed.Unknowable("spawn_registry", "owner_process_started_at", "Legacy registrations stored only the child process start time."),
            StateSchemaColumnSeed.Unknowable("spawn_registry", "owner_process_image_path", "Legacy registrations stored only the child process image path.")),
            ApplySpawnRegistryOwnerIdentitySchema),
        new(7, "spawn-registry-lifecycle", StateSchemaCompatibility.ExpandAddingColumns(
            StateSchemaColumnSeed.ConstantDefault("spawn_registry", "lifecycle", "'Owned'", "Every legacy registration belonged to its original owner before detach and transfer were supported.")),
            ApplySpawnRegistryLifecycleSchema),
        new(8, "state-outbox-lease-columns", StateSchemaCompatibility.ExpandAddingColumns(
            StateSchemaColumnSeed.Unknowable("state_outbox", "quarantined_at", "Legacy outbox rows stored no quarantine timestamp."),
            StateSchemaColumnSeed.Unknowable("state_outbox", "quarantine_reason", "Legacy outbox rows stored no quarantine reason."),
            StateSchemaColumnSeed.Unknowable("state_outbox", "processing_token", "Legacy outbox rows stored no processing lease token."),
            StateSchemaColumnSeed.Unknowable("state_outbox", "processing_started_at", "Legacy outbox rows stored no processing lease start time.")),
            (repository, connection) => repository.ApplyStateOutboxLeaseSchemaMigration(connection)),
        new(9, "source-backlog-authoritative-claims", StateSchemaCompatibility.Expand, ApplySourceBacklogClaimSchema),
        new(10, "goal-replacement-fingerprint-inputs", StateSchemaCompatibility.ExpandAddingColumns(
            StateSchemaColumnSeed.ConstantDefault("goal_replacement_audit", "objective_hash", "''", "Replay treats a blank objective hash as an uncaptured legacy input."),
            StateSchemaColumnSeed.ConstantDefault("goal_replacement_audit", "ordered_roles", "''", "Replay treats blank ordered roles as an uncaptured legacy input.")),
            ApplyGoalReplacementFingerprintInputSchema),
        new(11, "goal-replacement-assigned-agent-fingerprint-inputs", StateSchemaCompatibility.ExpandAddingColumns(
            StateSchemaColumnSeed.ConstantDefault("goal_replacement_audit", "assigned_agents", "''", "Replay selects the legacy fingerprint when assigned agents were not captured.")),
            ApplyGoalReplacementAssignedAgentFingerprintInputSchema),
        new(12, "goal-intake-request-ledger", StateSchemaCompatibility.Expand, ApplyGoalIntakeRequestSchema),
        new(13, "owned-build-run-roots", StateSchemaCompatibility.Expand, ApplyOwnedRunRootsSchema),
        new(14, "original-successful-promotion-facts", StateSchemaCompatibility.Expand, SqliteOrchestratorStateRepository.ApplyPromotionFactsSchema),
        new(15, "reconcile-sweep-remediation", StateSchemaCompatibility.Expand, ReconcileSweepRemediationStore.ApplyStateSchemaStep),
        new(16, "provider-connection-observations", StateSchemaCompatibility.Breaking("Adds a unique index on provider connection observations."),
            SqliteOrchestratorStateRepository.ApplyProviderConnectionsSchema),
        new(17, "goals-updated-at-index", StateSchemaCompatibility.Expand, ApplyGoalsUpdatedAtIndexSchema),
        new(18, "retain-provider-dispatch-evidence", StateSchemaCompatibility.ExpandAddingColumns(
            StateSchemaColumnSeed.Unknowable("provider_connection_observations", "prior_unavailable_result",
                "The previous unavailable result was overwritten by the latest observation."),
            StateSchemaColumnSeed.Unknowable("provider_connection_observations", "prior_unavailable_at",
                "The previous unavailable timestamp was overwritten by the latest observation.")),
            ApplyProviderDispatchEvidenceSchema)
    ];

    private static void ApplyProviderDispatchEvidenceSchema(SqliteConnection connection)
    {
        AddColumnIfMissing(connection, "provider_connection_observations", "prior_unavailable_result",
            "ALTER TABLE provider_connection_observations ADD COLUMN prior_unavailable_result INTEGER NULL");
        AddColumnIfMissing(connection, "provider_connection_observations", "prior_unavailable_at",
            "ALTER TABLE provider_connection_observations ADD COLUMN prior_unavailable_at TEXT NULL");
    }

    private static void RecordMinimumReaderVersion(
        SqliteConnection connection, int number, bool raise, Action<string>? statementObserver)
    {
        using var command = connection.CreateCommand();
        command.CommandText = raise
            ? """
              INSERT INTO meta (key, value) VALUES ($key, $number)
              ON CONFLICT(key) DO UPDATE SET value = MAX(CAST(meta.value AS INTEGER), CAST(excluded.value AS INTEGER))
              """
            : "INSERT OR IGNORE INTO meta (key, value) VALUES ($key, $number)";
        command.Parameters.AddWithValue("$key", MinimumReaderKey);
        command.Parameters.AddWithValue("$number", number.ToString(CultureInfo.InvariantCulture));
        statementObserver?.Invoke(command.CommandText);
        command.ExecuteNonQuery();
    }

    private static bool IsApplied(SqliteConnection connection, int migrationNumber)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM schema_migrations
            WHERE migration_number = $number
            """;
        command.Parameters.AddWithValue("$number", migrationNumber);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    internal static void ValidateMigrationSequence(IReadOnlyList<Migration> migrations, int runtimeMigrationNumber)
    {
        if (migrations.Count != runtimeMigrationNumber)
        {
            throw new InvalidOperationException(
                $"State database migrations must define exactly {runtimeMigrationNumber} numbered entries.");
        }

        for (var index = 0; index < migrations.Count; index++)
        {
            var expected = index + 1;
            var migration = migrations[index];
            if (migration.Number != expected)
            {
                throw new InvalidOperationException(
                    $"State database migration sequence must be contiguous; expected {expected}, found {migration.Number}.");
            }

            if (migration.Compatibility is not { Kind: StateSchemaCompatibilityKind.Expand or StateSchemaCompatibilityKind.Breaking })
                throw new InvalidOperationException($"State database migration {expected} must declare a compatibility class.");
        }
    }

    private static void ApplyGoalsUpdatedAtIndexSchema(SqliteConnection connection) =>
        ExecuteNonQuery(connection, "CREATE INDEX IF NOT EXISTS ix_goals_updated_at ON goals(updated_at)", statementObserver: null);

    private static void ApplyCleanupStateSchema(SqliteConnection connection)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS worktree_cleanup_backoff (
                path TEXT PRIMARY KEY NOT NULL,
                skip_until_utc TEXT NOT NULL,
                reason TEXT NOT NULL
            )
            """, statementObserver: null);
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS worktree_cleanup_journal (
                path TEXT PRIMARY KEY NOT NULL,
                first_seen_utc TEXT NOT NULL,
                last_seen_utc TEXT NOT NULL,
                last_operation TEXT NOT NULL,
                last_reason TEXT NOT NULL,
                skip_count INTEGER NOT NULL DEFAULT 0,
                escalated_at_utc TEXT NULL
            )
            """, statementObserver: null);
    }

    private static void ApplySpawnRegistrySchema(SqliteConnection connection)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS spawn_registry (
                id                 INTEGER PRIMARY KEY AUTOINCREMENT,
                owner_id           TEXT NOT NULL,
                process_id         INTEGER NOT NULL,
                process_started_at TEXT NOT NULL,
                image_path         TEXT NOT NULL,
                registered_at      TEXT NOT NULL,
                released_at        TEXT NULL,
                last_diagnostic    TEXT NULL
            )
            """, statementObserver: null);
        ExecuteNonQuery(
            connection,
            "CREATE INDEX IF NOT EXISTS ix_spawn_registry_active ON spawn_registry(released_at, process_id)",
            statementObserver: null);
    }

    private static void ApplySpawnRegistryOwnerIdentitySchema(SqliteConnection connection)
    {
        ExecuteNonQuery(connection, "ALTER TABLE spawn_registry ADD COLUMN owner_process_id INTEGER NULL", statementObserver: null);
        ExecuteNonQuery(connection, "ALTER TABLE spawn_registry ADD COLUMN owner_process_started_at TEXT NULL", statementObserver: null);
        ExecuteNonQuery(connection, "ALTER TABLE spawn_registry ADD COLUMN owner_process_image_path TEXT NULL", statementObserver: null);
    }

    private static void ApplySpawnRegistryLifecycleSchema(SqliteConnection connection)
    {
        ExecuteNonQuery(
            connection,
            "ALTER TABLE spawn_registry ADD COLUMN lifecycle TEXT NOT NULL DEFAULT 'Owned'",
            statementObserver: null);
    }

    private static void ApplyOwnedRunRootsSchema(SqliteConnection connection)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS owned_roots (
                id                       INTEGER PRIMARY KEY AUTOINCREMENT,
                canonical_path           TEXT NOT NULL UNIQUE,
                purpose                  TEXT NOT NULL,
                owner_process_id         INTEGER NOT NULL,
                owner_process_started_at TEXT NOT NULL,
                owner_process_image_path TEXT NOT NULL,
                goal_id                  TEXT NULL,
                dispatch_id              TEXT NULL,
                created_at               TEXT NOT NULL,
                last_used_at             TEXT NOT NULL,
                released_at              TEXT NULL,
                release_outcome           TEXT NULL,
                cleanup_state             TEXT NOT NULL DEFAULT 'Pending',
                cleanup_attempt_count     INTEGER NOT NULL DEFAULT 0,
                last_cleanup_holder       TEXT NULL,
                next_attempt_after        TEXT NULL
            )
            """, statementObserver: null);
        ExecuteNonQuery(
            connection,
            "CREATE INDEX IF NOT EXISTS ix_owned_roots_reap ON owned_roots(cleanup_state, id)",
            statementObserver: null);
    }

    private static void ApplyBacklogIntakeSchema(SqliteConnection connection)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS backlog_intake_records (
                source_backlog_item_id TEXT PRIMARY KEY,
                heading                TEXT NOT NULL,
                status                 TEXT NOT NULL,
                goal_id                TEXT NULL,
                started_at             TEXT NOT NULL,
                last_heartbeat_at      TEXT NOT NULL,
                owner_process_id       INTEGER NULL,
                stdout_path            TEXT NULL,
                stderr_path            TEXT NULL
            )
            """, statementObserver: null);
        ExecuteNonQuery(
            connection,
            "CREATE INDEX IF NOT EXISTS ix_backlog_intake_records_goal_id ON backlog_intake_records(goal_id)",
            statementObserver: null);
    }

    private static void ApplySourceBacklogClaimSchema(SqliteConnection connection)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS source_backlog_claims (
                backlog_item_id TEXT PRIMARY KEY NOT NULL,
                owner_goal_id   TEXT NOT NULL,
                coverage        TEXT NOT NULL,
                version         INTEGER NOT NULL,
                updated_at      TEXT NOT NULL
            )
            """, statementObserver: null);
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS goal_replacement_lineage (
                predecessor_goal_id TEXT PRIMARY KEY NOT NULL,
                successor_goal_id   TEXT NOT NULL UNIQUE,
                backlog_item_id     TEXT NOT NULL,
                request_id          TEXT NOT NULL UNIQUE,
                replaced_at         TEXT NOT NULL
            )
            """, statementObserver: null);
        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS ix_goal_replacement_lineage_backlog
            ON goal_replacement_lineage(backlog_item_id, replaced_at)
            """, statementObserver: null);
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS goal_replacement_audit (
                request_id                    TEXT PRIMARY KEY NOT NULL,
                fingerprint                   TEXT NOT NULL,
                outcome                       TEXT NOT NULL,
                backlog_item_id               TEXT NOT NULL,
                predecessor_goal_id           TEXT NOT NULL,
                successor_goal_id             TEXT NULL,
                disposition                   TEXT NOT NULL,
                reason                        TEXT NOT NULL,
                old_status                    TEXT NOT NULL,
                new_status                    TEXT NULL,
                coverage                      TEXT NOT NULL,
                actor                         TEXT NOT NULL,
                channel                       TEXT NOT NULL,
                authentication_assurance      TEXT NOT NULL,
                attempted_at                  TEXT NOT NULL,
                expected_owner_goal_id        TEXT NOT NULL,
                expected_claim_version        INTEGER NOT NULL,
                observed_owner_goal_id        TEXT NULL,
                observed_claim_version        INTEGER NULL,
                eligibility_facts_json        TEXT NOT NULL,
                failure_code                  TEXT NULL
            )
            """, statementObserver: null);
    }

    private static void ApplyGoalReplacementFingerprintInputSchema(SqliteConnection connection)
    {
        AddColumnIfMissing(
            connection,
            "goal_replacement_audit",
            "objective_hash",
            "ALTER TABLE goal_replacement_audit ADD COLUMN objective_hash TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing(
            connection,
            "goal_replacement_audit",
            "ordered_roles",
            "ALTER TABLE goal_replacement_audit ADD COLUMN ordered_roles TEXT NOT NULL DEFAULT ''");
    }

    private static void ApplyGoalReplacementAssignedAgentFingerprintInputSchema(SqliteConnection connection)
    {
        AddColumnIfMissing(
            connection,
            "goal_replacement_audit",
            "assigned_agents",
            "ALTER TABLE goal_replacement_audit ADD COLUMN assigned_agents TEXT NOT NULL DEFAULT ''");
    }

    private static void ApplyGoalIntakeRequestSchema(SqliteConnection connection)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS goal_intake_requests (
                request_key         TEXT PRIMARY KEY COLLATE BINARY,
                fingerprint_version INTEGER NOT NULL,
                fingerprint         TEXT NOT NULL,
                state               TEXT NOT NULL CHECK (state IN ('still-committing', 'created', 'failed')),
                created_at          TEXT NOT NULL,
                updated_at          TEXT NOT NULL,
                goal_id             TEXT NULL,
                failure_code        TEXT NULL,
                failure_detail      TEXT NULL,
                stdout_path         TEXT NULL,
                stderr_path         TEXT NULL,
                CHECK ((state = 'created' AND goal_id IS NOT NULL AND failure_code IS NULL) OR
                       (state = 'failed' AND goal_id IS NULL AND failure_code IS NOT NULL) OR
                       (state = 'still-committing' AND goal_id IS NULL AND failure_code IS NULL))
            )
            """, statementObserver: null);
        ExecuteNonQuery(
            connection,
            "CREATE INDEX IF NOT EXISTS ix_goal_intake_requests_state_goal ON goal_intake_requests(state, goal_id)",
            statementObserver: null);
    }

    private static void AddColumnIfMissing(
        SqliteConnection connection,
        string table,
        string column,
        string sql)
    {
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = $"PRAGMA table_info({table})";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                    return;
            }
        }

        ExecuteNonQuery(connection, sql, statementObserver: null);
    }

    private static void ExecuteNonQuery(
        SqliteConnection connection,
        string sql,
        Action<string>? statementObserver)
    {
        statementObserver?.Invoke(sql);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
