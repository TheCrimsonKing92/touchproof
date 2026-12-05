using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class AcceptanceLeaseCoordinationStore(
    string statePath, int busyTimeoutSeconds = 5, TimeProvider? timeProvider = null)
{
    private readonly string _path = PathFor(statePath);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    internal static string PathFor(string statePath) => Path.GetFullPath(statePath) + ".acceptance-leases.sqlite";

    internal bool TryClaim(string goalId, string owner, TimeSpan staleAfter, Action<SqliteConnection> begin) =>
        Transact(begin, command =>
        {
            var now = _timeProvider.GetUtcNow();
            // v1 owners are bound to exact journal instances and require journal recovery.
            command.CommandText = """
                DELETE FROM acceptance_lease_shadow
                WHERE goal_id = $goal
                  AND acquired_at < $stale
                  AND substr(owner, 1, length('goal-evidence:v1:')) <> 'goal-evidence:v1:'
                """;
            command.Parameters.AddWithValue("$goal", goalId);
            command.Parameters.AddWithValue("$stale", now.Subtract(staleAfter).ToString("O"));
            command.ExecuteNonQuery();

            command.CommandText = """
                INSERT OR IGNORE INTO acceptance_lease_shadow (goal_id, owner, acquired_at) VALUES ($goal, $owner, $at)
                """;
            command.Parameters.RemoveAt("$stale");
            command.Parameters.AddWithValue("$owner", owner);
            command.Parameters.AddWithValue("$at", now.ToString("O"));
            return command.ExecuteNonQuery() == 1;
        });

    internal bool TryReplace(string goalId, string expectedOwner, string successorOwner, Action<SqliteConnection> begin) =>
        Transact(begin, command =>
        {
            if (Delete(command, goalId, expectedOwner) != 1)
                return false;

            command.CommandText = """
                INSERT INTO acceptance_lease_shadow (goal_id, owner, acquired_at) VALUES ($goal, $owner, $at)
                """;
            command.Parameters["$owner"].Value = successorOwner;
            command.Parameters.AddWithValue("$at", _timeProvider.GetUtcNow().ToString("O"));
            command.ExecuteNonQuery();
            return true;
        });

    internal bool TryRenew(string goalId, string owner, Action<SqliteConnection> begin) =>
        Transact(begin, command =>
        {
            command.CommandText = """
                UPDATE acceptance_lease_shadow SET acquired_at = $at WHERE goal_id = $goal AND owner = $owner
                """;
            command.Parameters.AddWithValue("$goal", goalId);
            command.Parameters.AddWithValue("$owner", owner);
            command.Parameters.AddWithValue("$at", _timeProvider.GetUtcNow().ToString("O"));
            return command.ExecuteNonQuery() == 1;
        });

    internal void Release(string goalId, string owner, Action<SqliteConnection> begin) =>
        Transact(begin, command => Delete(command, goalId, owner));

    private static int Delete(SqliteCommand command, string goalId, string owner)
    {
        command.CommandText = "DELETE FROM acceptance_lease_shadow WHERE goal_id = $goal AND owner = $owner";
        command.Parameters.AddWithValue("$goal", goalId);
        command.Parameters.AddWithValue("$owner", owner);
        return command.ExecuteNonQuery();
    }

    internal AcceptanceLeaseShadowRecord? Read(string goalId)
    {
        if (!File.Exists(_path))
            return null;

        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'acceptance_lease_shadow'";
        if (command.ExecuteScalar() is null)
            return null;

        command.CommandText = "SELECT owner, acquired_at FROM acceptance_lease_shadow WHERE goal_id = $goal";
        command.Parameters.AddWithValue("$goal", goalId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new AcceptanceLeaseShadowRecord(goalId, reader.GetString(0), reader.GetString(1)) : null;
    }

    private TResult Transact<TResult>(Action<SqliteConnection> begin, Func<SqliteCommand, TResult> write)
    {
        using var connection = Open(SqliteOpenMode.ReadWriteCreate);
        begin(connection);
        // Disposing the connection rolls back an uncommitted transaction if a command fails.
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS acceptance_lease_shadow (
                goal_id TEXT NOT NULL PRIMARY KEY,
                owner TEXT NOT NULL,
                acquired_at TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();

        var result = write(command);
        command.Parameters.Clear();
        command.CommandText = "COMMIT";
        command.ExecuteNonQuery();
        return result;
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
