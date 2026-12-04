using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns its database and observes only connections to that path.
public sealed class GoalMetadataListingQueryPlanTests : IDisposable
{
    private const string UpdatedAtIndex = "ix_goals_updated_at";
    private readonly string _root = SharedTestSupport.CreateTempDirectory();
    private string DatabasePath => Path.Combine(_root, "state.db");

    [Fact]
    public async Task ListGoalMetadata_FreshStore_PlanHasNoTempBTree()
    {
        StateDbMigrations.EnsureUpToDate(DatabasePath);
        SeedGoals(300);

        await AssertListingUsesIndexWithoutTempBTree();
    }

    [Fact]
    public async Task ApplyCoreSchemaMigration_DroppedIndex_RecreatesIndexAndPlanHasNoTempBTree()
    {
        StateDbMigrations.EnsureUpToDate(DatabasePath);
        SeedGoals(300);

        using (var connection = StateDbConnectionFactory.Open(DatabasePath, StateDbConnectionProfile.ReadWrite))
        {
            Execute(connection, $"DROP INDEX {UpdatedAtIndex}");
            Assert.False(HasUpdatedAtIndex(connection));
            Assert.Equal(SqliteOrchestratorStateRepository.CurrentSchemaVersion,
                SqliteOrchestratorStateRepository.ValidateReadOnlySchema(DatabasePath));

            var repository = new SqliteOrchestratorStateRepository(DatabasePath);
            repository.ApplyCoreSchemaMigration(connection);
            Assert.True(HasUpdatedAtIndex(connection));
        }

        await AssertListingUsesIndexWithoutTempBTree();
    }

    [Fact]
    public async Task ListGoalMetadataAsync_ReadOnlyStore_ReturnsDescendingUpdatedAtWithMemoryTempStore()
    {
        StateDbMigrations.EnsureUpToDate(DatabasePath);
        var goals = SeedGoals(600);
        var databasePath = DatabasePath;
        long? tempStore = null;
        var hasUpdatedAtIndex = false;

        void ObserveConnection(SqliteConnection connection, string path)
        {
            if (path != databasePath)
                return;

            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA temp_store";
            tempStore = Assert.IsType<long>(command.ExecuteScalar());
            hasUpdatedAtIndex = HasUpdatedAtIndex(connection);
        }

        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(databasePath);
        IReadOnlyList<GoalSummary> summaries;
        StateDbConnectionFactory.ConnectionOpenedForDiagnostics += ObserveConnection;
        try
        {
            summaries = await repository.ListGoalMetadataAsync();
        }
        finally
        {
            StateDbConnectionFactory.ConnectionOpenedForDiagnostics -= ObserveConnection;
        }

        Assert.Equal<long?>(2, tempStore);
        Assert.True(hasUpdatedAtIndex);
        Assert.Equal(goals.OrderByDescending(goal => goal.UpdatedAt).Select(goal => goal.Id),
            summaries.Select(summary => summary.Id));
    }

    [Fact]
    public async Task EnsureUpToDate_StoreStoppedAtMigration16_AddsIndexOnceAndIsIdempotent()
    {
        StateDbMigrations.EnsureUpToDate(DatabasePath);
        SeedGoals(300);

        using var connection = StateDbConnectionFactory.Open(DatabasePath, StateDbConnectionProfile.ReadWrite);
        Execute(connection, $"DROP INDEX {UpdatedAtIndex}");
        Execute(connection, "DELETE FROM schema_migrations WHERE migration_number = 17");
        Assert.False(HasUpdatedAtIndex(connection));
        Assert.Equal(Enumerable.Range(1, 16).Select(number => number.ToString(CultureInfo.InvariantCulture)),
            ReadRows(connection, "SELECT CAST(migration_number AS TEXT) FROM schema_migrations ORDER BY migration_number"));

        StateDbMigrations.EnsureUpToDate(DatabasePath);

        Assert.True(HasUpdatedAtIndex(connection));
        Assert.Equal("goals-updated-at-index",
            Assert.Single(ReadRows(connection, "SELECT name FROM schema_migrations WHERE migration_number = 17")));
        await AssertListingUsesIndexWithoutTempBTree();

        const string schemaSql = """
            SELECT json_array(type, name, tbl_name, rootpage, sql)
            FROM sqlite_master ORDER BY type, name
            """;
        const string migrationsSql = """
            SELECT json_array(migration_number, name, applied_at)
            FROM schema_migrations ORDER BY migration_number
            """;
        var schema = ReadRows(connection, schemaSql);
        var migrations = ReadRows(connection, migrationsSql);
        StateDbMigrations.EnsureUpToDate(DatabasePath);
        Assert.Equal(schema, ReadRows(connection, schemaSql));
        Assert.Equal(migrations, ReadRows(connection, migrationsSql));
    }

    private async Task AssertListingUsesIndexWithoutTempBTree()
    {
        var statements = new List<string>();
        var repository = new SqliteOrchestratorStateRepository(DatabasePath, statements.Add);
        var summaries = await repository.ListGoalMetadataAsync(includeTerminalCreatedAt: true);
        Assert.NotEmpty(summaries);
        Assert.All(summaries, summary => Assert.Equal<DateTimeOffset?>(DateTimeOffset.UnixEpoch, summary.CreatedAt));
        var listing = Assert.Single(statements,
            statement => statement.Contains("ORDER BY updated_at DESC", StringComparison.Ordinal));

        using var connection = StateDbConnectionFactory.Open(DatabasePath, StateDbConnectionProfile.QueryOnlyRead);
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + listing;
        command.Parameters.AddWithValue("$include_terminal_created_at", 1);
        using var reader = command.ExecuteReader();
        var details = new List<string>();
        while (reader.Read())
            details.Add(reader.GetString(3));

        Assert.DoesNotContain(details, detail => detail.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(details, detail => detail.Contains(UpdatedAtIndex, StringComparison.Ordinal));
    }

    private (string Id, DateTimeOffset UpdatedAt)[] SeedGoals(int count)
    {
        var goals = Enumerable.Range(0, count)
            .Select(index => (Id: $"goal-{index:D3}", UpdatedAt: DateTimeOffset.UnixEpoch.AddSeconds(index)))
            .ToArray();
        new Random(0).Shuffle(goals);

        using var connection = StateDbConnectionFactory.Open(DatabasePath, StateDbConnectionProfile.ReadWrite);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO goals (id, status, objective, snapshot_json, version, updated_at)
            VALUES ($id, $status, 'Seeded goal',
                '{"Tasks":[],"Timeline":[{"OccurredAt":"1970-01-01T00:00:00Z"},{"OccurredAt":"1970-01-02T00:00:00Z"}]}',
                1, $updated_at)
            """;
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var status = command.Parameters.Add("$status", SqliteType.Text);
        var updatedAt = command.Parameters.Add("$updated_at", SqliteType.Text);
        var active = GoalStatus.Active.ToString();
        var completed = GoalStatus.Completed.ToString();
        for (var index = 0; index < goals.Length; index++)
        {
            var goal = goals[index];
            id.Value = goal.Id;
            status.Value = index % 2 == 0 ? active : completed;
            updatedAt.Value = goal.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        return goals;
    }

    private static bool HasUpdatedAtIndex(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM sqlite_master
                WHERE type = 'index' AND tbl_name = 'goals' AND name = $name
            )
            """;
        command.Parameters.AddWithValue("$name", UpdatedAtIndex);
        return Assert.IsType<long>(command.ExecuteScalar()) == 1;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string> ReadRows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(reader.GetString(0));

        return rows;
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
}
