using System.Globalization;
using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns its SQLite connection or temporary store.
public sealed class StateSchemaComputedSeedTests
{
    private const string ReadMinimum = "SELECT value FROM meta WHERE key = 'min_compatible_reader_version'";
    private const string ReadHighest = "SELECT CAST(MAX(migration_number) AS TEXT) FROM schema_migrations";
    private const string AddColumn = "ALTER TABLE schema_seed_fixture ADD COLUMN display_name TEXT NULL";
    private const string InsertLater = "INSERT INTO schema_seed_fixture (id, first_part, second_part) VALUES (4, 'late', 'writer')";

    private static readonly StateSchemaColumnSeed DisplayNameSeed =
        StateSchemaColumnSeed.Computed("schema_seed_fixture", "display_name", FrozenSeed.FillDisplayName);

    [Fact]
    public void SeedFillsHistoricalBatchesAndLaterInsertsWithoutRewritingValues()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        CreateHistoricalRows(connection);
        Execute(connection, AddColumn);
        Execute(connection, "UPDATE schema_seed_fixture SET display_name = 'already saved' WHERE id = 2");
        Assert.Equal(new[] { null, null, "already saved", null }, ReadValues(connection));

        var seed = Assert.IsType<Action<SqliteConnection>>(DisplayNameSeed.Seed);
        var before = TotalChanges(connection);
        seed(connection);
        Assert.Equal(before + 3, TotalChanges(connection));
        Assert.Equal(new[] { "first row", "second row", "already saved", "third row" }, ReadValues(connection));

        before = TotalChanges(connection);
        seed(connection);
        Assert.Equal(before, TotalChanges(connection));
        Assert.Equal(new[] { "first row", "second row", "already saved", "third row" }, ReadValues(connection));

        Execute(connection, InsertLater);
        Assert.Null(ReadValues(connection)[^1]);
        before = TotalChanges(connection);
        seed(connection);
        Assert.Equal(before + 1, TotalChanges(connection));
        Assert.Equal(new[] { "first row", "second row", "already saved", "third row", "late writer" }, ReadValues(connection));
    }

    [Fact]
    public void SetupReplaysAnAppliedExpandSeedAndPreservesTheMinimumReaderVersion()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var baseline = Assert.Single(fixture.Rows(ReadMinimum));
        var previousStep = int.Parse(Assert.Single(fixture.Rows(ReadHighest)), CultureInfo.InvariantCulture);
        var expand = new StateDbMigrations.Migration(previousStep + 1, "fixture-computed-seed",
            StateSchemaCompatibility.ExpandAddingColumns(DisplayNameSeed), connection => Execute(connection, AddColumn));
        using (var connection = fixture.Open())
            CreateHistoricalRows(connection);

        StateDbMigrations.EnsureUpToDate(fixture.DatabasePath, null, null, [expand]);

        var history = $"SELECT applied_at FROM schema_migrations WHERE migration_number = {expand.Number}";
        var appliedAt = Assert.Single(fixture.Rows(history));
        Assert.Equal(baseline, Assert.Single(fixture.Rows(ReadMinimum)));
        using (var connection = fixture.Open())
        {
            Assert.Equal(new[] { "first row", "second row", "stored source", "third row" }, ReadValues(connection));
            Execute(connection, InsertLater);
            Assert.Null(ReadValues(connection)[^1]);
        }

        StateDbMigrations.EnsureUpToDate(fixture.DatabasePath, null, null, [expand]);

        using var reopened = fixture.Open();
        Assert.Equal(new[] { "first row", "second row", "stored source", "third row", "late writer" }, ReadValues(reopened));
        Assert.Equal(appliedAt, Assert.Single(fixture.Rows(history)));
        Assert.Equal(expand.Number.ToString(CultureInfo.InvariantCulture), Assert.Single(fixture.Rows(ReadHighest)));
        Assert.Equal(baseline, Assert.Single(fixture.Rows(ReadMinimum)));
    }

    [Fact]
    public void DeclaredComputedSeedsHaveFrozenConnectionOnlySignatures()
    {
        var shippedSeeds = StateDbMigrations.Steps(new SqliteOrchestratorStateRepository(":memory:"))
            .SelectMany(step => step.Compatibility.Seeds);
        Assert.Equal(StateSchemaColumnSeedKind.Computed, DisplayNameSeed.Kind);

        foreach (var declaration in shippedSeeds.Prepend(DisplayNameSeed).Where(seed => seed.Kind == StateSchemaColumnSeedKind.Computed))
        {
            var seed = Assert.IsType<Action<SqliteConnection>>(declaration.Seed);
            Assert.Null(seed.Target);
            var method = seed.Method;
            Assert.True(method.IsStatic);
            Assert.Equal(typeof(void), method.ReturnType);
            Assert.Equal(typeof(SqliteConnection), Assert.Single(method.GetParameters()).ParameterType);

            var declaringType = Assert.IsAssignableFrom<Type>(method.DeclaringType);
            Assert.True(declaringType.IsAbstract && declaringType.IsSealed);
            const BindingFlags members = BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Assert.All(declaringType.GetFields(members), field => AssertFrozenType(field.FieldType));
            Assert.All(declaringType.GetMethods(members), helper =>
            {
                AssertFrozenType(helper.ReturnType);
                Assert.All(helper.GetParameters(), parameter => AssertFrozenType(parameter.ParameterType));
            });
        }
    }

    [Fact]
    public void ComputedSeedRejectsCapturingCallbacks()
    {
        var captured = new List<SqliteConnection>();
        var error = Assert.Throws<ArgumentException>(() =>
            StateSchemaColumnSeed.Computed("schema_seed_fixture", "display_name", connection => captured.Add(connection)));
        Assert.Equal("seed", error.ParamName);
    }

    private static void AssertFrozenType(Type type)
    {
        if (type.HasElementType)
        {
            AssertFrozenType(type.GetElementType()!);
            return;
        }

        Assert.True(type == typeof(SqliteConnection) || type.Namespace == "System" ||
            type.Namespace?.StartsWith("System.", StringComparison.Ordinal) == true,
            $"A frozen seed references application type {type} in its signature.");
        Assert.All(type.GetGenericArguments(), AssertFrozenType);
    }

    private static void CreateHistoricalRows(SqliteConnection connection) => Execute(connection, """
        CREATE TABLE schema_seed_fixture (id INTEGER PRIMARY KEY, first_part TEXT NOT NULL, second_part TEXT NOT NULL);
        INSERT INTO schema_seed_fixture VALUES (-1, 'first', 'row'), (0, 'second', 'row'), (2, 'stored', 'source'), (3, 'third', 'row');
        """);

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string?[] ReadValues(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT display_name FROM schema_seed_fixture ORDER BY id";
        using var reader = command.ExecuteReader();
        var values = new List<string?>();
        while (reader.Read())
            values.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
        return values.ToArray();
    }

    private static long TotalChanges(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT total_changes()";
        return Assert.IsType<long>(command.ExecuteScalar());
    }

    private static class FrozenSeed
    {
        private const int BatchSize = 2;

        internal static void FillDisplayName(SqliteConnection connection)
        {
            using var select = connection.CreateCommand();
            select.CommandText = """
                SELECT id, first_part, second_part FROM schema_seed_fixture
                WHERE id >= $first AND display_name IS NULL
                ORDER BY id LIMIT $batch
                """;
            var first = select.Parameters.AddWithValue("$first", long.MinValue);
            select.Parameters.AddWithValue("$batch", BatchSize);

            using var update = connection.CreateCommand();
            update.CommandText = """
                UPDATE schema_seed_fixture SET display_name = $value
                WHERE id = $id AND display_name IS NULL
                """;
            var id = update.Parameters.Add("$id", SqliteType.Integer);
            var value = update.Parameters.Add("$value", SqliteType.Text);
            var batch = new List<(long Id, string Value)>(BatchSize);

            while (true)
            {
                batch.Clear();
                using (var reader = select.ExecuteReader())
                {
                    while (reader.Read())
                        batch.Add((reader.GetInt64(0), reader.GetString(1) + " " + reader.GetString(2)));
                }

                foreach (var row in batch)
                {
                    id.Value = row.Id;
                    value.Value = row.Value;
                    update.ExecuteNonQuery();
                }

                if (batch.Count < BatchSize || batch[^1].Id == long.MaxValue)
                    return;
                first.Value = batch[^1].Id + 1;
            }
        }
    }
}
