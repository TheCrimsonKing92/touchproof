using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class AcceptanceStreamCleanupLedger(string databasePath)
{
    internal static readonly TimeSpan RetryWindow = TimeSpan.FromMinutes(5);

    internal static AcceptanceStreamCleanupLedger ForStorage(DotnetBuildStorageRoot storage) =>
        new(Path.Combine(storage.RootPath, "acceptance-stream-cleanup.db"));

    internal void Record(string path, string reason, DateTimeOffset now)
    {
        var holders = FileHandleHolders.Read(path).Format();
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO stream_cleanup (path, state, deadline_utc_ticks, reason, holders)
            VALUES ($path, 'Pending', $deadline, $reason, $holders)
            ON CONFLICT (path) DO NOTHING
            """;
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$deadline", now.Add(RetryWindow).UtcTicks);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$holders", holders);
        command.ExecuteNonQuery();
    }

    internal void Sweep(DateTimeOffset now)
    {
        if (!File.Exists(databasePath))
            return;

        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var pending = new List<(string Path, long Deadline, string Holders)>();
        using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = "SELECT path, deadline_utc_ticks, holders FROM stream_cleanup WHERE state = 'Pending'";
            using var reader = query.ExecuteReader();
            while (reader.Read())
                pending.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
        }

        foreach (var (path, deadline, previousHolders) in pending)
        {
            var failure = TryDelete(path);
            if (failure is not null && now.UtcTicks < deadline)
                continue;

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE stream_cleanup
                SET state = $state, reason = COALESCE($reason, reason), holders = COALESCE($holders, holders)
                WHERE path = $path AND state = 'Pending'
                """;
            command.Parameters.AddWithValue("$path", path);
            command.Parameters.AddWithValue("$state", failure is null ? "Deleted" : "Escalated");
            command.Parameters.AddWithValue("$reason", (object?)failure ?? DBNull.Value);
            command.Parameters.AddWithValue("$holders",
                failure is null ? DBNull.Value : CurrentOrLastKnownHolders(path, previousHolders));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal static string? TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null; // Broader attempt-directory cleanup already removed it.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return exception.Message;
        }
    }

    private static string CurrentOrLastKnownHolders(string path, string previousHolders)
    {
        var current = FileHandleHolders.Read(path);
        return current.Holders.Count > 0 ? current.Format() : $"current={current.Format()}; initial={previousHolders}";
    }

    private SqliteConnection Open()
    {
        var connection = SqliteStoreConnectionPolicy.Open(databasePath, readOnly: false,
            SqliteStoreDurability.Strict, foreignKeys: false, operationTag: "acceptance-stream-cleanup");
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS stream_cleanup (
                    path TEXT PRIMARY KEY NOT NULL,
                    state TEXT NOT NULL CHECK (state IN ('Pending', 'Deleted', 'Escalated')),
                    deadline_utc_ticks INTEGER NOT NULL,
                    reason TEXT NOT NULL,
                    holders TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS stream_cleanup_pending ON stream_cleanup (path) WHERE state = 'Pending';
                """;
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
