using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class AcceptanceLeaseCoordinationStore(string statePath, int busyTimeoutSeconds = 5)
{
    private readonly string _path = PathFor(statePath);

    internal static string PathFor(string statePath) => Path.GetFullPath(statePath) + ".acceptance-leases.sqlite";

    internal void Write(string goalId, AcceptanceLeaseShadowRecord? record)
    {
        using var connection = Open(SqliteOpenMode.ReadWriteCreate);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS acceptance_lease_shadow (
                goal_id TEXT NOT NULL PRIMARY KEY,
                owner TEXT NOT NULL,
                acquired_at TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();

        command.Parameters.AddWithValue("$goal", goalId);
        if (record is null)
        {
            command.CommandText = "DELETE FROM acceptance_lease_shadow WHERE goal_id = $goal";
        }
        else
        {
            command.CommandText = """
                INSERT INTO acceptance_lease_shadow (goal_id, owner, acquired_at) VALUES ($goal, $owner, $at)
                ON CONFLICT (goal_id) DO UPDATE SET owner = excluded.owner, acquired_at = excluded.acquired_at
                WHERE owner <> excluded.owner OR acquired_at <> excluded.acquired_at
                """;
            command.Parameters.AddWithValue("$owner", record.Owner);
            command.Parameters.AddWithValue("$at", record.AcquiredAt);
        }

        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal AcceptanceLeaseShadowRecord? Read(string goalId)
    {
        if (!File.Exists(_path))
            return null;

        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT owner, acquired_at FROM acceptance_lease_shadow WHERE goal_id = $goal";
        command.Parameters.AddWithValue("$goal", goalId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new AcceptanceLeaseShadowRecord(goalId, reader.GetString(0), reader.GetString(1)) : null;
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = busyTimeoutSeconds
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
