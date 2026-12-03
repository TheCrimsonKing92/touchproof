using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns its database and observes only connections to that path.
public sealed class StateDbReadOnlyTempStoreTests : IDisposable
{
    private const long MemoryTempStore = 2;
    private readonly string _root = SharedTestSupport.CreateTempDirectory();

    [Fact]
    public void Open_ReadOnlyProfiles_UseMemoryTempStore()
    {
        var databasePath = MigrateStore();
        foreach (var profile in Enum.GetValues<StateDbConnectionProfile>())
        {
            if (profile == StateDbConnectionProfile.ReadWrite)
                continue;

            using var connection = StateDbConnectionFactory.Open(databasePath, profile);
            var tempStore = ReadTempStore(connection);
            Assert.True(tempStore == MemoryTempStore, $"Expected temp_store=2 for {profile}, but got {tempStore}.");
        }
    }

    [Fact]
    public void Open_ReadWriteProfile_DoesNotSelectMemoryTempStore()
    {
        using var connection = StateDbConnectionFactory.Open(MigrateStore(), StateDbConnectionProfile.ReadWrite);
        Assert.NotEqual(MemoryTempStore, ReadTempStore(connection));
    }

    [Fact]
    public async Task ListGoalMetadataAsync_ReadOnlyStore_OrdersGoalsByUpdatedAtDescending()
    {
        const int goalCount = 600;
        var databasePath = MigrateStore();
        var goals = Enumerable.Range(0, goalCount)
            .Select(index => (Id: $"goal-{index:D3}", UpdatedAt: DateTimeOffset.UnixEpoch.AddSeconds(index)))
            .ToArray();
        new Random(0).Shuffle(goals);
        SeedGoals(databasePath, goals);

        long? tempStore = null;
        void ObserveConnection(SqliteConnection connection, string path)
        {
            if (path == databasePath)
                tempStore = ReadTempStore(connection);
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

        Assert.Equal<long?>(MemoryTempStore, tempStore);
        Assert.Equal(goalCount, summaries.Count);
        Assert.Equal(goals.OrderByDescending(goal => goal.UpdatedAt).Select(goal => goal.Id),
            summaries.Select(summary => summary.Id));
    }

    private string MigrateStore()
    {
        var databasePath = Path.Combine(_root, "state.db");
        StateDbMigrations.EnsureUpToDate(databasePath);
        return databasePath;
    }

    private static long ReadTempStore(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA temp_store";
        return Assert.IsType<long>(command.ExecuteScalar());
    }

    private static void SeedGoals(string databasePath, (string Id, DateTimeOffset UpdatedAt)[] goals)
    {
        using var connection = StateDbConnectionFactory.Open(databasePath, StateDbConnectionProfile.ReadWrite);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO goals (id, status, objective, snapshot_json, version, updated_at)
            VALUES ($id, $status, 'Seeded goal', '{"Tasks":[]}', 1, $updated_at)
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
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
}
