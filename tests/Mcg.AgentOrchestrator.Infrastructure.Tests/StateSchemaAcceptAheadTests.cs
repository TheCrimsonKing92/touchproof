using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: every case uses its own state store.
public sealed class StateSchemaAcceptAheadTests
{
    private const string ReadMinimum = "SELECT value FROM meta WHERE key = 'min_compatible_reader_version'";

    [Fact]
    public void AcceptsExpandAheadUntilTheRecordedMinimumExceedsRuntime()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        RestoreVersion17MigrationMetadata(fixture);

        AssertCurrent(fixture.DatabasePath, 16);

        SetMinimum(fixture, "17");
        AssertNewer(fixture.DatabasePath, 16, highest: 17);
    }

    [Fact]
    public void ProviderDispatchEvidenceUpgrade_RequiresVersion18AndRejectsVersion17()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        RestoreVersion17MigrationMetadata(fixture);
        AssertCurrent(fixture.DatabasePath, 17);

        var pending = StateDbMigrations.Plan(fixture.DatabasePath);
        Assert.True(pending.RequiresMigration);
        Assert.Equal(StateSchemaCompatibilityKind.Breaking, StateDbMigrations.ClassifyPendingStateSteps(pending));
        StateDbMigrations.EnsureUpToDate(fixture.DatabasePath);

        Assert.Equal("18", Assert.Single(fixture.Rows(ReadMinimum)));
        AssertNewer(fixture.DatabasePath, 17, highest: 18);
        AssertCurrent(fixture.DatabasePath, 18);
    }

    [Fact]
    public void LegacyStoreRequiresAnExactMatchAndTheReadPathsLeaveItUnstamped()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        Assert.Equal(1, Execute(fixture, "DELETE FROM meta WHERE key = 'min_compatible_reader_version'"));

        AssertNewer(fixture.DatabasePath, 16, highest: 18);
        AssertCurrent(fixture.DatabasePath, 18);
        Assert.Empty(fixture.Rows(ReadMinimum));
    }

    [Fact]
    public void MissingMetaTableDoesNotAuthorizeAnAheadStore()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        Execute(fixture, "DROP TABLE meta");
        AssertNewer(fixture.DatabasePath, 16, highest: 18);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("19")]
    public void InvalidMinimumDoesNotAuthorizeAnAheadStore(string value)
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        SetMinimum(fixture, value);
        var error = Assert.Throws<InvalidOperationException>(() => StateDbMigrations.Plan(fixture.DatabasePath, 16));
        Assert.Contains("invalid min_compatible_reader_version", error.Message);
        Assert.False(StateDbMigrations.IsUpToDate(fixture.DatabasePath, 16));
    }

    [Fact]
    public void MissingStepInAheadPartOfHistoryIsStillRejected()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        Assert.Equal(1, Execute(fixture, "DELETE FROM schema_migrations WHERE migration_number = 17"));
        var error = Assert.Throws<InvalidOperationException>(() => StateDbMigrations.Plan(fixture.DatabasePath, 16));
        Assert.Contains("State migration history has gaps", error.Message);
        Assert.False(StateDbMigrations.IsUpToDate(fixture.DatabasePath, 16));
    }

    [Fact]
    public void BehindStoreStillRequiresSetup()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        RestoreVersion17MigrationMetadata(fixture);
        Assert.Equal(2, Execute(fixture, "DELETE FROM schema_migrations WHERE migration_number > 15"));
        Assert.Equal("16", Assert.Single(fixture.Rows(ReadMinimum)));
        var plan = StateDbMigrations.Plan(fixture.DatabasePath);
        Assert.Equal(15, plan.RecordedVersion);
        Assert.True(plan.RequiresMigration);
        Assert.False(plan.IsNewer);
        Assert.False(StateDbMigrations.IsUpToDate(fixture.DatabasePath));
    }

    private static void AssertCurrent(string path, int runtime)
    {
        var plan = StateDbMigrations.Plan(path, runtime);
        Assert.Equal(runtime, plan.RecordedVersion);
        Assert.False(plan.IsNewer);
        Assert.False(plan.RequiresMigration);
        Assert.Equal("current", plan.Action);
        Assert.True(StateDbMigrations.IsUpToDate(path, runtime));
    }

    private static void AssertNewer(string path, int runtime, int highest)
    {
        var plan = StateDbMigrations.Plan(path, runtime);
        Assert.Equal(highest, plan.RecordedVersion);
        Assert.True(plan.IsNewer);
        Assert.False(plan.RequiresMigration);
        Assert.False(StateDbMigrations.IsUpToDate(path, runtime));
    }

    private static void RestoreVersion17MigrationMetadata(GoalTaskHistoryTestFixture fixture)
    {
        Assert.Equal(1, Execute(fixture, "DELETE FROM schema_migrations WHERE migration_number = 18"));
        SetMinimum(fixture, "16");
    }

    private static void SetMinimum(GoalTaskHistoryTestFixture fixture, string value)
    {
        using var connection = fixture.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE meta SET value = $value WHERE key = 'min_compatible_reader_version'";
        command.Parameters.AddWithValue("$value", value);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static int Execute(GoalTaskHistoryTestFixture fixture, string sql)
    {
        using var connection = fixture.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteNonQuery();
    }
}
