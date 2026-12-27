using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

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
