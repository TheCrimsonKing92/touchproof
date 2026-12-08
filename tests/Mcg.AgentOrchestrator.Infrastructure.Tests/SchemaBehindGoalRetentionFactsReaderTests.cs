using System.Globalization;
using System.Security.Cryptography;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class SchemaBehindGoalRetentionFactsReaderTests : IDisposable
{
    private const string GoalId = "aaaa0001000000000000000000000000";
    private static readonly DateTimeOffset UpdatedAt = new(2026, 1, 15, 12, 30, 0, TimeSpan.FromHours(-6));
    private readonly string _temp = Directory.CreateTempSubdirectory("schema-behind-facts-").FullName;
    private string Db => Path.Combine(_temp, "state.db");

    [Fact]
    public void Read_ReturnsStoredFactsWithoutChangingStoreBytes()
    {
        CreateSchemaBehindStore();
        InsertGoal(GoalId, "Completed", UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
        var before = SHA256.HashData(File.ReadAllBytes(Db));

        var facts = SchemaBehindGoalRetentionFactsReader.Read(Db);

        Assert.NotNull(facts);
        Assert.Equal(new StoredGoalRetentionFact(GoalId, GoalStatus.Completed, UpdatedAt), Assert.Single(facts));
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(Db)));
        Assert.False(StateDbMigrations.IsUpToDate(Db));
    }

    [Fact]
    public void Read_MissingFileReturnsNull()
    {
        Assert.Null(SchemaBehindGoalRetentionFactsReader.Read(Db));
        Assert.False(File.Exists(Db));
    }

    [Theory]
    [InlineData("ALTER TABLE goals RENAME TO goals_legacy")]
    [InlineData("ALTER TABLE goals RENAME COLUMN status TO legacy_status")]
    [InlineData("ALTER TABLE goals RENAME COLUMN updated_at TO legacy_updated_at")]
    public void Read_MissingTableOrColumnReturnsNull(string alter)
    {
        CreateSchemaBehindStore();
        Execute(alter);

        Assert.Null(SchemaBehindGoalRetentionFactsReader.Read(Db));
    }

    [Theory]
    [InlineData(null, "Active")]
    [InlineData("aaaa0002000000000000000000000000", "unknown-status")]
    [InlineData("aaaa0002000000000000000000000000", "2147483647")]
    [InlineData("aaaa0002000000000000000000000000", "active")]
    public void Read_InvalidRowReturnsNullForWholeStore(string? id, string status)
    {
        CreateSchemaBehindStore();
        var updated = UpdatedAt.ToString("O", CultureInfo.InvariantCulture);
        InsertGoal(GoalId, "Completed", updated);
        InsertGoal(id, status, updated);

        Assert.Null(SchemaBehindGoalRetentionFactsReader.Read(Db));
    }

    [Fact]
    public void Read_EmptyGoalsTableReturnsEmptyFacts()
    {
        CreateSchemaBehindStore();

        var facts = SchemaBehindGoalRetentionFactsReader.Read(Db);

        Assert.NotNull(facts);
        Assert.Empty(facts);
    }

    [Fact]
    public void Read_UnparseableUpdatedTimeReturnsFactWithNullTime()
    {
        CreateSchemaBehindStore();
        InsertGoal(GoalId, "Completed", "unknown-time");

        var facts = SchemaBehindGoalRetentionFactsReader.Read(Db);

        Assert.NotNull(facts);
        Assert.Equal(new StoredGoalRetentionFact(GoalId, GoalStatus.Completed, null), Assert.Single(facts));
    }

    private void CreateSchemaBehindStore()
    {
        StateDbMigrations.EnsureUpToDate(Db);
        Execute("DELETE FROM schema_migrations WHERE migration_number = (SELECT MAX(migration_number) FROM schema_migrations)");
        Assert.False(StateDbMigrations.IsUpToDate(Db));
    }

    private void InsertGoal(string? id, string status, string updated)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO goals (id, status, objective, updated_at, snapshot_json) VALUES ($id, $status, 'probe fixture', $updated, '{}')";
        command.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$updated", updated);
        command.ExecuteNonQuery();
    }

    private void Execute(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={Db};Pooling=False");
        connection.Open();
        return connection;
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);
}
