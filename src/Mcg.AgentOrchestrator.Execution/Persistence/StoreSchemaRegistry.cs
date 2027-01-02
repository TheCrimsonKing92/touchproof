using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Inventory entries describe owning store schemas. A null version means the store does not
// use StoreSchemaVersions setup; it does not assert that its schema is unversioned or version zero.
public sealed record StoreSchemaEntry(
    string StoreName, string SourceFile, string Database, string Family, int? CurrentVersion);

// An extracted schema fragment declares its existing owner here, rather than inventing a store.
[AttributeUsage(AttributeTargets.Method)]
public sealed class StoreSchemaSourceAttribute(string storeName, string sourceFile) : Attribute
{
    public string StoreName { get; } = storeName;
    public string SourceFile { get; } = sourceFile;
}

public static class StoreSchemaRegistry
{
    public static StoreSchemaEntry ExperimentReplay { get; } =
        new("experiment-replay", "src/Mcg.AgentOrchestrator.Execution/Persistence/ExperimentReplayStore.cs", "experiment-replay.db", "review", 1);
    private const string Persistence = "src/Mcg.AgentOrchestrator.Execution/Persistence/";
    private const string Conductor = "src/Mcg.AgentOrchestrator.App/Orchestration/";

    public static StoreSchemaEntry Portfolio { get; } =
        new("portfolio", Persistence + "PortfolioStore.cs", "portfolio.db", "portfolio", 4);

    public static StoreSchemaEntry Experiments { get; } =
        new("experiments", Persistence + "ExperimentStore.cs", "experiments.db", "experiment", 1);

    public static StoreSchemaEntry Backlog { get; } =
        new("backlog", Persistence + "BacklogStore.cs", "backlog.db", "backlog", 4);

    public static StoreSchemaEntry OperatorIntents { get; } =
        new("operator-intents", Persistence + "OperatorIntentStore.cs", SqliteOperatorIntentStore.DatabaseFileName, "backlog", 7);

    public static StoreSchemaEntry OperatorLessons { get; } =
        new("operator-lessons", Persistence + "OperatorLessonStore.cs", "operator-lessons.db", "backlog", 1);

    public static StoreSchemaEntry OperatorEscapes { get; } =
        new("operator-escapes", Persistence + "OperatorEscapeStore.cs", "operator-escapes.db", "backlog", 1);

    public static StoreSchemaEntry DriverUsage { get; } =
        new("driver-usage", Persistence + "DriverUsageStore.cs", SqliteDriverUsageStore.DatabaseFileName, "backlog", 1);

    public static StoreSchemaEntry OperatorDirectives { get; } =
        new("operator-directives", Persistence + "OperatorDirectiveStoreSetup.cs", "operator-directives.db", "backlog", 1);

    public static StoreSchemaEntry CohortAcceptance { get; } =
        new("cohort-acceptance", Persistence + "CohortAcceptanceStore.cs", "cohort-acceptance.db", "cohort", 3);

    public static StoreSchemaEntry CohortAttributionRetractions { get; } =
        new("cohort-attribution-retractions", Persistence + "CohortAcceptanceStore.AttributionRetractions.cs", "cohort-acceptance.db", "cohort", 1);

    public static StoreSchemaEntry SoloInheritedReceipts { get; } =
        new("solo-inherited-receipts", Persistence + "SoloInheritedReceiptStore.cs", SoloInheritedReceiptStore.FileName, "landing", 1);

    public static StoreSchemaEntry MergeTrainAcceptance { get; } =
        new("merge-train-acceptance", Persistence + "MergeTrainAcceptanceStore.cs", "merge-train-acceptance.db", "cohort", 3);

    public static StoreSchemaEntry MultiRepositoryLandings { get; } =
        new("multi-repository-landings", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/MultiRepositoryLandingRecordStore.cs", "multi-repository-landings.db", "landing", null);

    public static StoreSchemaEntry DogfoodLog { get; } =
        new("dogfood-log", Persistence + "DogfoodLogStore.cs", "dogfood-log.db", "collaboration", 1);

    public static StoreSchemaEntry AuthorClaims { get; } =
        new("author-claims", Conductor + "ConductorAuthorClaimStore.cs", "author-claims.db", "conductor", 1);

    public static StoreSchemaEntry StewardTriggers { get; } =
        new("steward-triggers", Persistence + "StewardTriggerStoreSetup.cs", "steward-triggers.db", "conductor", 1);

    public static StoreSchemaEntry JudgePanel { get; } =
        new("judge-panel", Conductor + "ConductorJudgePanelCaseStore.Schema.cs", "judge-panel.db", "conductor", 3);

    public static StoreSchemaEntry BoardFill { get; } =
        new("board-fill", Conductor + "ConductorBoardFillDraftStore.cs", "board-fill.db", "conductor", 1);

    public static StoreSchemaEntry ProgressiveReviewGlanceCircuit { get; } =
        new("progressive-review-glance-circuit", Persistence + "ProgressiveReviewGlanceCircuitStore.cs", "progressive-review-glance-circuit.db", "review", 1);

    public static StoreSchemaEntry ProgressiveReviewSteering { get; } =
        new("progressive-review-steering", Persistence + "ProgressiveReviewSteeringStoreSetup.cs", "progressive-review-steering.db", "review", 1);

    public static StoreSchemaEntry CollaborationItems { get; } =
        new("collaboration-items", Persistence + "CollaborationItemStore.Storage.cs", "collaboration-items.db", "collaboration", 1);

    public static StoreSchemaEntry RunEvents { get; } =
        new("run-events", Persistence + "RunEventStore.cs", "run-events.db", "collaboration", 1);

    // Format level 2 adds goal_timeline and permits TimelineInTable; level 1 permits task histories. Separate
    // from the core meta schema_version and from the inventory's setup ownership.
    public static StoreSchemaEntry StateStoreFormat { get; } =
        new("orchestrator-state", Persistence + "StateStoreFormatFence.cs", "state.db", "review", 2);

    // Source fragments of one database are separate inventory entries, not separate databases.
    public static IReadOnlyList<StoreSchemaEntry> Inventory { get; } = Array.AsReadOnly<StoreSchemaEntry>(
    [
        Portfolio,
        Experiments,
        ExperimentReplay,
        Backlog,
        OperatorIntents,
        OperatorLessons,
        OperatorEscapes,
        DriverUsage,
        OperatorDirectives,
        CohortAcceptance,
        CohortAttributionRetractions,
        SoloInheritedReceipts,
        new("solo-baseline-repair", Persistence + "SoloBaselineRepairStore.cs", SoloBaselineRepairStore.FileName, "landing", null),
        MergeTrainAcceptance,
        MultiRepositoryLandings,
        CollaborationItems,
        RunEvents,
        DogfoodLog,
        new("practice-registry", Persistence + "PracticeRegistryStore.cs", "state.db", "collaboration", null),
        AuthorClaims,
        StewardTriggers,
        JudgePanel,
        BoardFill,
        ProgressiveReviewGlanceCircuit,
        ProgressiveReviewSteering,
        new("provider-hold-index", Persistence + "ProviderHoldIndexPass.cs", "provider-hold-index.db", "review", null),
        // CLI-owned output artifact, independently versioned with PRAGMA user_version.
        new("impact-replay-checkpoint", Conductor + "ImpactReplayCheckpointStore.cs", "impact-replay.checkpoint.db", "report-artifact", null),
        new("reconcile-sweep-remediation", Persistence + "ReconcileSweepRemediationStore.cs", "state.db", "review", null),
        new("acceptance-lease-coordination", Persistence + "AcceptanceLeaseCoordinationStore.cs", "state.db.acceptance-leases.sqlite", "review", null),
        new("acceptance-stream-cleanup", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceStreamCleanupLedger.cs", "acceptance-stream-cleanup.db", "conductor", null),
        new("gate-class-samples", Conductor + "GateClassSampleStore.cs", "gate-class-samples.db", "conductor", null),
        new("orchestrator-state", Persistence + "SqliteOrchestratorStateRepository.cs", "state.db", "review", null),
        new("goal-build-root-index", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalBuildRootIndex.cs", "state.db", "conductor", null),
        new("state-history", Persistence + "StateDbMigrations.cs", "state.db", "state-history", null),
        new("schema-registry", Persistence + "StoreSchemaRegistry.cs", "per-database", "schema-registry", null)
    ]);
}

public enum StoreSchemaState { Missing, Older, Current, Newer }

public static class StoreSchemaVersions
{
    public const string TableName = "store_schema_versions";

    // Both probes accept an already-open connection and only issue SELECT statements.
    public static int? Read(SqliteConnection connection, string storeName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = $table";
        cmd.Parameters.AddWithValue("$table", TableName);
        if (cmd.ExecuteScalar() is null)
            return null;

        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT version FROM store_schema_versions WHERE store_name = $store";
        cmd.Parameters.AddWithValue("$store", storeName);
        var version = cmd.ExecuteScalar();
        return version is null ? null : Convert.ToInt32(version, CultureInfo.InvariantCulture);
    }

    public static StoreSchemaState Verify(SqliteConnection connection, StoreSchemaEntry entry) =>
        Verify(connection, entry, out _);

    public static StoreSchemaState Verify(SqliteConnection connection, StoreSchemaEntry entry, out int? recorded)
    {
        var current = RequireVersion(entry);
        recorded = Read(connection, entry.StoreName);
        return recorded switch
        {
            null => StoreSchemaState.Missing,
            var value when value < current => StoreSchemaState.Older,
            var value when value > current => StoreSchemaState.Newer,
            _ => StoreSchemaState.Current
        };
    }

    // The store owns schema changes and holds its write transaction through version recording.
    // This operation records the applied schema; it does not run another store's migrations.
    public static void UpgradeToCurrent(SqliteConnection connection, StoreSchemaEntry entry)
    {
        var current = RequireVersion(entry);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS store_schema_versions (
                store_name TEXT NOT NULL PRIMARY KEY,
                version INTEGER NOT NULL,
                applied_at TEXT NOT NULL
            ) WITHOUT ROWID
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT INTO store_schema_versions (store_name, version, applied_at)
            VALUES ($store, $version, $appliedAt)
            ON CONFLICT(store_name) DO UPDATE SET version = excluded.version, applied_at = excluded.applied_at
            WHERE store_schema_versions.version < excluded.version
            """;
        cmd.Parameters.AddWithValue("$store", entry.StoreName);
        cmd.Parameters.AddWithValue("$version", current);
        cmd.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private static int RequireVersion(StoreSchemaEntry entry) => entry.CurrentVersion
        ?? throw new InvalidOperationException($"Store '{entry.StoreName}' has not been converted to versioned setup.");
}
