using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns its database and migration list.
public sealed class StateSchemaMinimumReaderVersionTests
{
    private const string ReadMinimum = "SELECT value FROM meta WHERE key = 'min_compatible_reader_version'";
    private const string ReadHighest = "SELECT CAST(MAX(migration_number) AS TEXT) FROM schema_migrations";

    private static readonly StateDbMigrations.Migration Expand = new(
        19, "synthetic-expand", StateSchemaCompatibility.Expand,
        connection => Execute(connection, "CREATE INDEX IF NOT EXISTS ix_schema_fixture ON goals (objective)"));

    private static readonly StateDbMigrations.Migration Breaking = new(
        20, "synthetic-breaking", StateSchemaCompatibility.Breaking("Drops the test index."),
        connection => Execute(connection, "DROP INDEX ix_schema_fixture"));

    [Fact]
    public void FreshSetupRecordsMinimumAtLastBreakingStep()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        Assert.Equal("18", Assert.Single(fixture.Rows(ReadHighest)));
        Assert.Equal("16", Assert.Single(fixture.Rows(ReadMinimum)));
    }

    [Fact]
    public void ExpandPreservesMinimumAndBreakingRaisesIt()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var initial = Assert.Single(fixture.Rows(ReadMinimum));
        Apply(fixture, [Expand]);
        AssertApplied(fixture, 19);
        Assert.Equal(initial, Assert.Single(fixture.Rows(ReadMinimum)));
        Assert.Single(fixture.Rows("SELECT name FROM sqlite_schema WHERE name = 'ix_schema_fixture'"));

        Apply(fixture, [Expand, Breaking]);
        AssertApplied(fixture, 20);
        Assert.Equal("20", Assert.Single(fixture.Rows(ReadMinimum)));
        Assert.Empty(fixture.Rows("SELECT name FROM sqlite_schema WHERE name = 'ix_schema_fixture'"));
    }

    [Fact]
    public void LegacySetupSeedsItsExistingHighestStepBeforeExpand()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        using (var connection = fixture.Open())
            Execute(connection, "DELETE FROM meta WHERE key = 'min_compatible_reader_version'");
        Assert.Empty(fixture.Rows(ReadMinimum));

        Apply(fixture, [Expand]);

        AssertApplied(fixture, 19);
        Assert.Equal("18", Assert.Single(fixture.Rows(ReadMinimum)));
        Assert.True(StateDbMigrations.IsUpToDate(fixture.DatabasePath, 18));
    }

    [Fact]
    public void RollbackRestoresBreakingStepSchemaHistoryAndMinimum()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        Apply(fixture, [Expand]);
        AssertApplied(fixture, 19);
        var initial = Assert.Single(fixture.Rows(ReadMinimum));
        Assert.Single(fixture.Rows("SELECT name FROM sqlite_schema WHERE name = 'ix_schema_fixture'"));

        var failure = new InvalidOperationException("Injected failure before commit.");
        var error = Assert.Throws<InvalidOperationException>(() => Apply(fixture, [Expand, Breaking], sql =>
        {
            if (sql == "COMMIT")
                throw failure;
        }));
        Assert.Same(failure, error);

        AssertApplied(fixture, 19);
        Assert.Equal(initial, Assert.Single(fixture.Rows(ReadMinimum)));
        Assert.Single(fixture.Rows("SELECT name FROM sqlite_schema WHERE name = 'ix_schema_fixture'"));
    }

    private static void Apply(
        GoalTaskHistoryTestFixture fixture, IReadOnlyList<StateDbMigrations.Migration> steps, Action<string>? observer = null) =>
        StateDbMigrations.EnsureUpToDate(fixture.DatabasePath, observer, telemetryOptions: null, additionalSteps: steps);

    private static void AssertApplied(GoalTaskHistoryTestFixture fixture, int number) =>
        Assert.Equal(number.ToString(CultureInfo.InvariantCulture), Assert.Single(fixture.Rows(ReadHighest)));

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
