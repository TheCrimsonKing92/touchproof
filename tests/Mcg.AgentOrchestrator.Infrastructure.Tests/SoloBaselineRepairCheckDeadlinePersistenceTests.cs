using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns a private SQLite file and manual clock.
public sealed class SoloBaselineRepairCheckDeadlinePersistenceTests
{
    [Fact]
    public void Reopen_and_claim_replay_preserve_the_original_key_and_deadline()
    {
        using var check = new SoloRepairCheckTestDatabase();
        const string key = "original-request";
        var claimedAt = check.Clock.GetUtcNow().UtcTicks;
        Assert.Equal(SoloRepairCheckTransitionKind.Applied, check.Apply(new SoloRepairCheckEvent.Claim(key)).Kind);
        Assert.Equal(claimedAt, check.ClaimTime(key));

        check.Reopen();
        check.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(SoloRepairCheckTransitionKind.Replayed, check.Apply(new SoloRepairCheckEvent.Claim(key)).Kind);
        Assert.Equal(claimedAt, check.ClaimTime(key));
        check.Clock.Advance(TimeSpan.FromMinutes(31));

        Assert.Equal(new(SoloRepairCheckTransitionKind.Applied, SoloRepairCheckState.CheckUnresolved),
            check.Apply(new SoloRepairCheckEvent.Deadline(key)));
        Assert.Equal("unresolved", check.Store.ReadCheck(key)?.Outcome);
        Assert.Equal(claimedAt, check.ClaimTime(key));
    }

    [Fact]
    public void Legacy_unfinished_claim_adopts_one_window_without_resetting_it_on_reopen()
    {
        using var check = new SoloRepairCheckTestDatabase(legacyKey: "old-request");
        const string key = "old-request";
        Assert.Equal(DBNull.Value, check.ClaimTime(key));
        Assert.Equal(new(SoloRepairCheckTransitionKind.Applied, SoloRepairCheckState.Claimed),
            check.Apply(new SoloRepairCheckEvent.Deadline(key)));
        var adoptedAt = check.Clock.GetUtcNow().UtcTicks;
        Assert.Equal(adoptedAt, check.ClaimTime(key));

        check.Reopen();
        check.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(SoloRepairCheckRejection.NotDue, check.Apply(new SoloRepairCheckEvent.Deadline(key)).Rejection);
        check.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(SoloRepairCheckState.CheckUnresolved, check.Apply(new SoloRepairCheckEvent.Deadline(key)).State);
        Assert.Equal("unresolved", check.Store.ReadCheck(key)?.Outcome);
        Assert.Equal(adoptedAt, check.ClaimTime(key));
    }
}

internal sealed class SoloRepairCheckTestDatabase : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("solo-check-");
    private string Path => System.IO.Path.Combine(_directory.FullName, SoloBaselineRepairStore.FileName);

    internal SoloRepairCheckTestDatabase(string? legacyKey = null)
    {
        if (legacyKey is not null)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE solo_repair_check (request_key TEXT PRIMARY KEY, result TEXT);
                INSERT INTO solo_repair_check (request_key) VALUES ($key);
                """;
            command.Parameters.AddWithValue("$key", legacyKey);
            command.ExecuteNonQuery();
        }

        Store = new SoloBaselineRepairStore(Path);
    }

    internal SoloBaselineRepairStore Store { get; private set; }
    internal ManualClock Clock { get; } = new();

    internal void Reopen() => Store = new SoloBaselineRepairStore(Path);

    internal SoloRepairCheckTransitionOutcome Apply(SoloRepairCheckEvent checkEvent) =>
        SoloBaselineRepairTransitions.Apply(Store, checkEvent, Clock);

    internal object? ClaimTime(string key) => ReadScalar(
        "SELECT claimed_at_utc_ticks FROM solo_repair_check WHERE request_key = $key", key);

    internal string? ResultJson(string key) => ReadScalar(
        "SELECT result FROM solo_repair_check WHERE request_key = $key", key) as string;

    private object? ReadScalar(string sql, string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose() => _directory.Delete(recursive: true);

    internal sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan elapsed) => _now += elapsed;
    }
}
