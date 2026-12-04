using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using SQLitePCL;

// Parallel-safe: each trace is registered on a private in-memory connection.
public sealed class StateSchemaStepClassificationTests
{
    [Fact]
    public void ProductionStepsDeclareCompatibility()
    {
        var steps = Steps();
        Assert.NotEmpty(steps);
        StateDbMigrations.ValidateMigrationSequence(steps, steps.Length);
        Assert.All(steps, step =>
        {
            Assert.True(step.Compatibility.Kind is StateSchemaCompatibilityKind.Expand or StateSchemaCompatibilityKind.Breaking);
            if (step.Compatibility.Kind == StateSchemaCompatibilityKind.Breaking)
                Assert.False(string.IsNullOrWhiteSpace(step.Compatibility.Reason));
        });
        Assert.Equal(new[] { 1, 5, 16 }, steps
            .Where(step => step.Number <= 17 && step.Compatibility.Kind == StateSchemaCompatibilityKind.Breaking)
            .Select(step => step.Number));
    }

    [Fact]
    public void UndeclaredStepIsRejected()
    {
        var step = new StateDbMigrations.Migration(1, "undeclared", null!, _ => { });
        var error = Assert.Throws<InvalidOperationException>(() => StateDbMigrations.ValidateMigrationSequence([step], 1));
        Assert.Contains("must declare a compatibility class", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t")]
    public void BreakingStepRequiresAReason(string reason)
    {
        var error = Assert.Throws<ArgumentException>(() => StateSchemaCompatibility.Breaking(reason));
        Assert.Equal("reason", error.ParamName);
    }

    [Fact]
    public void ProductionExpandStepsUseOnlyAllowlistedSql()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        foreach (var step in Steps())
        {
            var statements = Trace(connection, () => step.Apply(connection));
            Assert.NotEmpty(statements);
            var disallowed = statements.Where(sql => !StateSchemaStatementClassifier.IsExpand(sql)).ToArray();
            if (step.Compatibility.Kind == StateSchemaCompatibilityKind.Expand)
                Assert.True(disallowed.Length == 0,
                    $"Expand step {step.Number} ({step.Name}) emitted: {string.Join(Environment.NewLine, disallowed)}");
        }
    }

    [Fact]
    public void StepEightAddsFourNullableColumnsToOldOutbox()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE state_outbox (id TEXT PRIMARY KEY, kind TEXT NOT NULL, payload_json TEXT NOT NULL)";
        command.ExecuteNonQuery();

        var step = Assert.Single(Steps(), step => step.Number == 8);
        Assert.Equal(StateSchemaCompatibilityKind.Expand, step.Compatibility.Kind);
        var statements = Trace(connection, () => step.Apply(connection));
        Assert.Equal(new[]
        {
            "ALTER TABLE state_outbox ADD COLUMN quarantined_at TEXT NULL",
            "ALTER TABLE state_outbox ADD COLUMN quarantine_reason TEXT NULL",
            "ALTER TABLE state_outbox ADD COLUMN processing_token TEXT NULL",
            "ALTER TABLE state_outbox ADD COLUMN processing_started_at TEXT NULL"
        }, statements.Where(sql => sql.StartsWith("ALTER TABLE", StringComparison.OrdinalIgnoreCase)));
        Assert.All(statements, sql => Assert.True(StateSchemaStatementClassifier.IsExpand(sql), sql));
    }

    [Theory]
    [InlineData("ALTER TABLE goals DROP COLUMN objective")]
    [InlineData("ALTER TABLE goals ADD COLUMN x TEXT NOT NULL")]
    [InlineData("-- PRAGMA table_info='goals'\nALTER TABLE goals DROP COLUMN objective")]
    [InlineData("-- PRAGMA user_version=17")]
    [InlineData("ALTER TABLE goals ADD COLUMN x TEXT NOT NULL DEFAULT NULL")]
    [InlineData("ALTER TABLE goals ADD COLUMN x TEXT DEFAULT CURRENT_TIMESTAMP")]
    [InlineData("ALTER TABLE goals ADD COLUMN x INTEGER DEFAULT (1 + 2)")]
    [InlineData("ALTER TABLE goals ADD COLUMN x INTEGER REFERENCES other(id)")]
    [InlineData("ALTER TABLE goals ADD COLUMN x INTEGER GENERATED ALWAYS AS (1)")]
    [InlineData("CREATE UNIQUE INDEX IF NOT EXISTS ix ON goals (id)")]
    [InlineData("CREATE TABLE goals (id TEXT)")]
    [InlineData("CREATE TABLE IF NOT EXISTS goals AS SELECT id FROM other")]
    [InlineData("CREATE INDEX IF NOT EXISTS ix ON goals (id); DROP TABLE goals")]
    [InlineData("UPDATE goals SET objective = 'changed'")]
    [InlineData("INSERT OR IGNORE INTO goals (id) VALUES ('a')")]
    public void UnlistedStatementIsRejected(string statement) =>
        Assert.False(StateSchemaStatementClassifier.IsExpand(statement));

    [Theory]
    [InlineData("-- PRAGMA table_info='state_outbox'")]
    [InlineData("ALTER TABLE goals ADD COLUMN x INTEGER NOT NULL DEFAULT -1")]
    [InlineData("ALTER TABLE goals ADD COLUMN x TEXT NOT NULL DEFAULT ('x')")]
    [InlineData("alter /* checked */ table [goals] add column \"not null\" TEXT DEFAULT ('x; -- ''why''');")]
    [InlineData("ALTER TABLE goals ADD COLUMN x BLOB NOT NULL DEFAULT X'00ff'")]
    [InlineData("CREATE INDEX IF NOT EXISTS ix ON goals (id) WHERE objective IS NOT NULL;")]
    public void ListedStatementIsAccepted(string statement) =>
        Assert.True(StateSchemaStatementClassifier.IsExpand(statement));

    private static StateDbMigrations.Migration[] Steps() =>
        StateDbMigrations.Steps(new SqliteOrchestratorStateRepository(":memory:"));

    private static List<string> Trace(SqliteConnection connection, Action apply)
    {
        var statements = new List<string>();
        delegate_trace callback = (_, statement) => statements.Add(statement.utf8_to_string());
        raw.sqlite3_trace(connection.Handle, callback, null);
        try
        {
            apply();
        }
        finally
        {
            raw.sqlite3_trace(connection.Handle, (delegate_trace)null!, null);
            GC.KeepAlive(callback);
        }
        return statements;
    }
}
