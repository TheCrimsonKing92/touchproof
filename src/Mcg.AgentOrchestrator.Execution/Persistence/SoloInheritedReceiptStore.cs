using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed record SoloInheritedReceipt(GoalId GoalId, string CandidateRevision,
    string ObservedMainRevision, string MergeBaseRevision,
    IReadOnlyList<string> InheritedTests, IReadOnlyList<string> ChangedPaths);

public sealed class SoloInheritedReceiptStore(string databasePath)
{
    internal const string FileName = "solo-inherited-receipts.db";

    public static void Setup(string dbPath)
    {
        using var connection = OpenDestination(dbPath);
        EnsureSchema(connection);
    }

    public void Record(SoloInheritedReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.InheritedTests.Count == 0 ||
            !string.Equals(receipt.MergeBaseRevision, receipt.ObservedMainRevision, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Solo inherited evidence must reproduce failures at observed main.", nameof(receipt));
        using var connection = OpenInitialized();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO solo_inherited_receipts(
                goal_id, candidate_revision, observed_main_revision, merge_base_revision,
                inherited_tests_json, changed_paths_json)
            VALUES ($goal, $candidate, $main, $baseline, $tests, $paths)
            ON CONFLICT(goal_id, candidate_revision, observed_main_revision) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$goal", receipt.GoalId.Value);
        command.Parameters.AddWithValue("$candidate", receipt.CandidateRevision);
        command.Parameters.AddWithValue("$main", receipt.ObservedMainRevision);
        command.Parameters.AddWithValue("$baseline", receipt.MergeBaseRevision);
        command.Parameters.AddWithValue("$tests", JsonSerializer.Serialize(receipt.InheritedTests));
        command.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(receipt.ChangedPaths));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<SoloInheritedReceipt> Read(
        string observedMainRevision, GoalId excludingGoal, string excludingCandidate)
    {
        using var connection = OpenInitialized();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT goal_id, candidate_revision, observed_main_revision, merge_base_revision,
                inherited_tests_json, changed_paths_json
            FROM solo_inherited_receipts
            WHERE observed_main_revision=$main AND goal_id<>$goal AND candidate_revision<>$candidate
            ORDER BY sequence, goal_id;
            """;
        command.Parameters.AddWithValue("$main", observedMainRevision);
        command.Parameters.AddWithValue("$goal", excludingGoal.Value);
        command.Parameters.AddWithValue("$candidate", excludingCandidate);
        using var reader = command.ExecuteReader();
        var receipts = new List<SoloInheritedReceipt>();
        while (reader.Read())
            receipts.Add(new(new GoalId(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), JsonSerializer.Deserialize<string[]>(reader.GetString(4))
                    ?? throw new InvalidDataException("Solo inherited identities are missing."),
                JsonSerializer.Deserialize<string[]>(reader.GetString(5))
                    ?? throw new InvalidDataException("Solo candidate changed paths are missing.")));
        return receipts;
    }

    private static SqliteConnection OpenDestination(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, "PRAGMA busy_timeout=5000;");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        var entry = StoreSchemaRegistry.SoloInheritedReceipts;
        if (StoreSchemaVersions.Verify(connection, entry) is StoreSchemaState.Current or StoreSchemaState.Newer)
            return;

        Execute(connection, "BEGIN IMMEDIATE");
        try
        {
            if (StoreSchemaVersions.Verify(connection, entry) is StoreSchemaState.Missing or StoreSchemaState.Older)
            {
                Execute(connection, """
                    CREATE TABLE IF NOT EXISTS solo_inherited_receipts(
                        sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                        goal_id TEXT NOT NULL,
                        candidate_revision TEXT NOT NULL,
                        observed_main_revision TEXT NOT NULL,
                        merge_base_revision TEXT NOT NULL,
                        inherited_tests_json TEXT NOT NULL,
                        changed_paths_json TEXT NOT NULL,
                        UNIQUE(goal_id, candidate_revision, observed_main_revision));
                    CREATE INDEX IF NOT EXISTS ix_solo_inherited_receipts_main
                        ON solo_inherited_receipts(observed_main_revision, sequence);
                    CREATE TABLE IF NOT EXISTS solo_inherited_receipt_import(
                        completed INTEGER PRIMARY KEY CHECK(completed = 1));
                    """);
                StoreSchemaVersions.UpgradeToCurrent(connection, entry);
            }
            Execute(connection, "COMMIT");
        }
        catch
        {
            try { Execute(connection, "ROLLBACK"); } catch { }
            throw;
        }
    }

    private SqliteConnection OpenInitialized()
    {
        var connection = OpenDestination(databasePath);
        try
        {
            EnsureSchema(connection);
            ImportLegacyReceiptsOnce(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void ImportLegacyReceiptsOnce(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM solo_inherited_receipt_import WHERE completed = 1";
        if (command.ExecuteScalar() is not null)
            return;

        // A concurrent opener may finish the import while this connection waits for the write lock.
        using var transaction = connection.BeginTransaction(deferred: false);
        command.Transaction = transaction;
        if (command.ExecuteScalar() is null)
        {
            command.CommandText = "SELECT 1 FROM solo_inherited_receipts LIMIT 1";
            if (command.ExecuteScalar() is null)
                CopyLegacyReceipts(connection, transaction);

            command.CommandText = "INSERT INTO solo_inherited_receipt_import VALUES (1)";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void CopyLegacyReceipts(SqliteConnection destination, SqliteTransaction transaction)
    {
        var legacyPath = Path.Combine(Path.GetDirectoryName(destination.DataSource)!,
            StoreSchemaRegistry.CohortAcceptance.Database);
        if (!StoreSetupRunner.TargetExists(legacyPath))
            return;

        using var legacy = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = legacyPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        legacy.Open();
        using var snapshot = legacy.BeginTransaction(deferred: true);
        using var select = legacy.CreateCommand();
        select.Transaction = snapshot;
        select.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'solo_inherited_receipts'";
        if (select.ExecuteScalar() is null)
            return;

        select.CommandText = """
            SELECT sequence, goal_id, candidate_revision, observed_main_revision, merge_base_revision,
                inherited_tests_json, changed_paths_json
            FROM solo_inherited_receipts ORDER BY sequence;
            """;
        using var rows = select.ExecuteReader();
        using var insert = destination.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO solo_inherited_receipts(sequence, goal_id, candidate_revision, observed_main_revision,
                merge_base_revision, inherited_tests_json, changed_paths_json)
            VALUES ($sequence, $goal, $candidate, $main, $baseline, $tests, $paths);
            """;
        foreach (var parameter in new[] { "$sequence", "$goal", "$candidate", "$main", "$baseline", "$tests", "$paths" })
            insert.Parameters.AddWithValue(parameter, DBNull.Value);
        while (rows.Read())
        {
            for (var column = 0; column < rows.FieldCount; column++)
                insert.Parameters[column].Value = rows.GetValue(column);
            insert.ExecuteNonQuery();
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
