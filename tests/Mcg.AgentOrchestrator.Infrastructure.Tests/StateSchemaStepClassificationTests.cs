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
    public void ProductionExpandStepsUseAllowlistedSqlAndDeclareColumnSeeds()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        foreach (var step in Steps())
        {
            var statements = Trace(connection, () => step.Apply(connection));
            Assert.NotEmpty(statements);
            if (step.Compatibility.Kind != StateSchemaCompatibilityKind.Expand)
                continue;

            // Step 1 creates the current outbox shape on a fresh database.
            if (step.Number == 8)
                statements.AddRange(TraceLegacyOutboxStep(step));

            var disallowed = statements.Where(sql => !StateSchemaStatementClassifier.IsExpand(sql)).ToArray();
            Assert.True(disallowed.Length == 0,
                $"Expand step {step.Number} ({step.Name}) emitted: {string.Join(Environment.NewLine, disallowed)}");
            AssertColumnSeeds(step, statements);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public void UnknowableSeedRequiresAReason(string? reason)
    {
        var error = Assert.ThrowsAny<ArgumentException>(() => StateSchemaColumnSeed.Unknowable("goals", "seeded", reason!));
        Assert.Equal("reason", error.ParamName);
    }

    [Fact]
    public void ExpandAddingColumnsRejectsDuplicateTargetsRegardlessOfCase()
    {
        var first = StateSchemaColumnSeed.Unknowable("goals", "seeded", "Legacy rows did not capture a value.");
        var second = StateSchemaColumnSeed.ConstantDefault("GOALS", "Seeded", "''", "Blank represents an uncaptured value.");

        var error = Assert.Throws<ArgumentException>(() => StateSchemaCompatibility.ExpandAddingColumns(first, second));

        Assert.Equal("seeds", error.ParamName);
    }

    [Fact]
    public void ExpandAddingColumnsPreservesDistinctNonAsciiTargets()
    {
        var first = StateSchemaColumnSeed.Unknowable("goals", "état", "Legacy rows did not capture a value.");
        var second = StateSchemaColumnSeed.Unknowable("goals", "État", "Legacy rows did not capture a value.");

        var compatibility = StateSchemaCompatibility.ExpandAddingColumns(first, second);

        Assert.Equal(new[] { first, second }, compatibility.Seeds);
    }

    [Fact]
    public void CoverageRejectsAnAddedColumnWhenOnlyAnotherTableDeclaresIt()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE fixture (id INTEGER); CREATE TABLE sibling (id INTEGER)";
        command.ExecuteNonQuery();
        var step = new StateDbMigrations.Migration(1, "missing-seed", StateSchemaCompatibility.ExpandAddingColumns(
            StateSchemaColumnSeed.Unknowable("SIBLING", "ADDED", "Legacy rows did not capture a value.")),
            _ =>
            {
                command.CommandText = "ALTER TABLE sibling ADD COLUMN added TEXT; ALTER TABLE fixture ADD COLUMN added TEXT";
                command.ExecuteNonQuery();
            });

        var statements = Trace(connection, () => step.Apply(connection));

        var error = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertColumnSeeds(step, statements));
        Assert.Contains("fixture.added requires exactly one seed declaration", error.Message);
    }

    [Fact]
    public void StepEightAddsFourNullableColumnsToOldOutbox()
    {
        var step = Assert.Single(Steps(), step => step.Number == 8);
        Assert.Equal(StateSchemaCompatibilityKind.Expand, step.Compatibility.Kind);
        var statements = TraceLegacyOutboxStep(step);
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

    [Theory]
    [InlineData("ALTER TABLE main.[goals] ADD COLUMN \"ordered\"\"roles\" TEXT DEFAULT ('x; -- ''why''');", "goals", "ordered\"roles", "'x; -- ''why'''", true)]
    [InlineData("ALTER TABLE `spawn``registry` ADD [owner id] INTEGER DEFAULT NULL", "spawn`registry", "owner id", null, true)]
    [InlineData("ALTER TABLE goals ADD COLUMN value INTEGER DEFAULT -1", "goals", "value", "-1", true)]
    [InlineData("ALTER TABLE goals DROP COLUMN objective", "", "", null, false)]
    public void AddedColumnReaderReturnsTargetAndNonNullDefault(
        string statement, string table, string column, string? defaultLiteral, bool added)
    {
        Assert.Equal(added, StateSchemaStatementClassifier.TryReadAddedColumn(
            statement, out var actualTable, out var actualColumn, out var actualDefault));
        Assert.Equal(table, actualTable);
        Assert.Equal(column, actualColumn);
        Assert.Equal(defaultLiteral, actualDefault);
    }

    private static void AssertColumnSeeds(StateDbMigrations.Migration step, List<string> statements)
    {
        var matched = new HashSet<StateSchemaColumnSeed>();
        foreach (var sql in statements)
        {
            if (!StateSchemaStatementClassifier.TryReadAddedColumn(sql, out var table, out var column, out var defaultLiteral))
                continue;

            var declarations = step.Compatibility.Seeds.Where(seed => seed.Targets(table, column)).ToArray();
            Assert.True(declarations.Length == 1,
                $"Expand step {step.Number} ({step.Name}): {table}.{column} requires exactly one seed declaration.");
            var declaration = declarations[0];
            matched.Add(declaration);

            if (defaultLiteral is not null)
                Assert.Equal(StateSchemaColumnSeedKind.ConstantDefault, declaration.Kind);
            if (declaration.Kind == StateSchemaColumnSeedKind.ConstantDefault)
            {
                Assert.NotNull(defaultLiteral);
                Assert.Equal(defaultLiteral, declaration.DefaultSql);
            }
            if (declaration.Kind is StateSchemaColumnSeedKind.ConstantDefault or StateSchemaColumnSeedKind.Unknowable)
                Assert.False(string.IsNullOrWhiteSpace(declaration.Reason), $"Missing reason for {table}.{column}.");
        }

        Assert.All(step.Compatibility.Seeds, seed => Assert.True(matched.Contains(seed),
            $"Expand step {step.Number} ({step.Name}) declared a seed for {seed.Table}.{seed.Column} without adding that column."));
    }

    private static List<string> TraceLegacyOutboxStep(StateDbMigrations.Migration step)
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE state_outbox (id TEXT PRIMARY KEY, kind TEXT NOT NULL, payload_json TEXT NOT NULL)";
        command.ExecuteNonQuery();
        return Trace(connection, () => step.Apply(connection));
    }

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
