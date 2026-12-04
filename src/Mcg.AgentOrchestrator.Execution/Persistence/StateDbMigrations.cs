using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static class StateDbMigrations
{
    private sealed record Migration(int Number, string Name, Action<SqliteConnection> Apply);
    private const int CurrentMigrationNumber = 17;

    public static StoreSetupPlanEntry Plan(string dbPath)
    {
        StoreSetupRunner.WorkspacePathGuard(dbPath);
        if (!StoreSetupRunner.TargetExists(dbPath)) return new("state-migrations", dbPath, null, CurrentMigrationNumber);
        using var snapshot = new StoreInspectionSnapshot(dbPath);
        using var command = snapshot.Connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = 'meta'";
        if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0)
        {
            command.CommandText = "SELECT value FROM meta WHERE key = 'schema_version'";
            var stored = command.ExecuteScalar()?.ToString();
            if (stored is not null && (!int.TryParse(stored, NumberStyles.None, CultureInfo.InvariantCulture, out var coreVersion) ||
                coreVersion > int.Parse(SqliteOrchestratorStateRepository.CurrentSchemaVersion, CultureInfo.InvariantCulture)))
                throw new InvalidOperationException($"State store '{dbPath}' records incompatible core schema version {stored}; runtime supports {SqliteOrchestratorStateRepository.CurrentSchemaVersion}. Use a compatible runtime or independently verified recovery; older setup cannot repair this schema.");
        }
        command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = 'schema_migrations'";
        if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
            return new("state-migrations", dbPath, null, CurrentMigrationNumber);
        command.CommandText = "SELECT COALESCE(MAX(migration_number), 0) FROM schema_migrations";
        var maximum = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        command.CommandText = "SELECT COUNT(*) FROM schema_migrations WHERE migration_number BETWEEN 1 AND $current";
        command.Parameters.AddWithValue("$current", CurrentMigrationNumber);
        var count = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (maximum <= CurrentMigrationNumber && count != maximum)
            throw new InvalidOperationException($"State migration history has gaps: {dbPath}.");
        if (maximum == CurrentMigrationNumber && !string.Equals(snapshot.ReadJournalMode(), "wal", StringComparison.OrdinalIgnoreCase))
            return new("state-migrations", dbPath, CurrentMigrationNumber - 1, CurrentMigrationNumber);
        return new("state-migrations", dbPath, maximum, CurrentMigrationNumber);
    }

    /// <summary>
    /// Reports whether the published state store already has every numbered migration.
    /// This probe is read-only; callers that observe <see langword="false"/> must acquire
    /// explicit migration authority before calling <see cref="EnsureUpToDate(string)"/>.
    /// </summary>
    public static bool IsUpToDate(string dbPath)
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
        migrations.CommandText = """
            SELECT COUNT(*)
            FROM schema_migrations
            WHERE migration_number BETWEEN 1 AND $current
            """;
        migrations.Parameters.AddWithValue("$current", CurrentMigrationNumber);
        if (Convert.ToInt32(migrations.ExecuteScalar(), CultureInfo.InvariantCulture) != CurrentMigrationNumber)
            return false;
        migrations.CommandText = "SELECT MAX(migration_number) FROM schema_migrations";
        if (Convert.ToInt32(migrations.ExecuteScalar(), CultureInfo.InvariantCulture) != CurrentMigrationNumber)
            return false;
        migrations.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = 'meta'";
        if (Convert.ToInt32(migrations.ExecuteScalar(), CultureInfo.InvariantCulture) == 0) return false;
        migrations.CommandText = "SELECT value FROM meta WHERE key = 'schema_version'";
        return string.Equals(migrations.ExecuteScalar()?.ToString(), SqliteOrchestratorStateRepository.CurrentSchemaVersion, StringComparison.Ordinal);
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
        SqliteWriteTelemetryOptions? telemetryOptions)
    {
        StoreSetupRunner.RequireCompatible([Plan(dbPath)]);
        var repository = new SqliteOrchestratorStateRepository(
            dbPath,
            statementObserver,
            telemetryOptions);
        using var connection = StateDbConnectionFactory.Open(
            dbPath,
            StateDbConnectionProfile.ReadWrite,
            telemetryOptions?.BusyTimeoutMilliseconds,
            statementObserver);
        var journalMode = StateDbConnectionFactory.ReadJournalMode(connection, statementObserver);

        ExecuteNonQuery(connection, "BEGIN IMMEDIATE", statementObserver);
        try
        {
            ExecuteNonQuery(connection, """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    migration_number INTEGER PRIMARY KEY,
                    name             TEXT NOT NULL,
                    applied_at       TEXT NOT NULL
                )
                """, statementObserver);

            var migrations = new Migration[]
            {
                new(1, "core-state-schema", repository.ApplyCoreSchemaMigration),
                new(2, "worktree-cleanup-state", ApplyCleanupStateSchema),
                new(3, "spawn-registry", ApplySpawnRegistrySchema),
                new(4, "backlog-intake-records", ApplyBacklogIntakeSchema),
                new(5, "model-fit-outcome-backfill", repository.ApplyModelFitHistoryBackfillMigration),
                new(6, "spawn-registry-owner-identity", ApplySpawnRegistryOwnerIdentitySchema),
                new(7, "spawn-registry-lifecycle", ApplySpawnRegistryLifecycleSchema),
                new(8, "state-outbox-lease-columns", repository.ApplyStateOutboxLeaseSchemaMigration),
                new(9, "source-backlog-authoritative-claims", ApplySourceBacklogClaimSchema),
                new(10, "goal-replacement-fingerprint-inputs", ApplyGoalReplacementFingerprintInputSchema),
                new(11, "goal-replacement-assigned-agent-fingerprint-inputs", ApplyGoalReplacementAssignedAgentFingerprintInputSchema),
                new(12, "goal-intake-request-ledger", ApplyGoalIntakeRequestSchema),
                new(13, "owned-build-run-roots", ApplyOwnedRunRootsSchema),
                new(14, "original-successful-promotion-facts", SqliteOrchestratorStateRepository.ApplyPromotionFactsSchema),
                new(15, "reconcile-sweep-remediation", ReconcileSweepRemediationStore.ApplyStateSchemaStep),
                new(16, "provider-connection-observations", SqliteOrchestratorStateRepository.ApplyProviderConnectionsSchema),
                new(17, "goals-updated-at-index", ApplyGoalsUpdatedAtIndexSchema)
            };
            ValidateMigrationSequence(migrations);

            foreach (var migration in migrations)
            {
                if (IsApplied(connection, migration.Number))
                    continue;

                migration.Apply(connection);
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

    private static void ValidateMigrationSequence(IReadOnlyList<Migration> migrations)
    {
        if (migrations.Count != CurrentMigrationNumber)
        {
            throw new InvalidOperationException(
                $"State database migrations must define exactly {CurrentMigrationNumber} numbered entries.");
        }

        for (var index = 0; index < migrations.Count; index++)
        {
            var expected = index + 1;
            if (migrations[index].Number != expected)
            {
                throw new InvalidOperationException(
                    $"State database migration sequence must be contiguous; expected {expected}, found {migrations[index].Number}.");
            }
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
