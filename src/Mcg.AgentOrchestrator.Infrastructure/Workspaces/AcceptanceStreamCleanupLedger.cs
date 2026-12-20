using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class AcceptanceStreamCleanupLedger(
    string databasePath, string? fallbackDatabasePath = null, string? recoveryDatabasePath = null)
{
    private const string DatabaseName = "acceptance-stream-cleanup.db";
    internal static readonly TimeSpan RetryWindow = TimeSpan.FromMinutes(5);
    internal const string UnconfirmedExitReason = "Owned lane process exit was not confirmed before stream cleanup.";

    private readonly string _fallbackDatabasePath = fallbackDatabasePath ??
        Path.Combine(Path.GetDirectoryName(databasePath)!, "acceptance-stream-cleanup-fallback", Path.GetFileName(databasePath));

    internal static AcceptanceStreamCleanupLedger ForStorage(DotnetBuildStorageRoot storage)
    {
        // The primary and fallback share a build root. Keep recovery records outside that root.
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var stateRoot = string.IsNullOrWhiteSpace(localData)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mcg-agent-orchestrator")
            : Path.Combine(localData, "Mcg.AgentOrchestrator");
        var buildRoot = OperatingSystem.IsWindows() ? storage.RootPath.ToUpperInvariant() : storage.RootPath;
        var storageId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(buildRoot)));
        return new(Path.Combine(storage.RootPath, DatabaseName), recoveryDatabasePath:
            Path.Combine(stateRoot, "acceptance-stream-cleanup-recovery", storageId, DatabaseName));
    }

    internal void Record(string path, string reason, DateTimeOffset now, bool ownedExitConfirmed)
    {
        var holders = FileHandleHolders.Read(path).Format();
        var deadline = now.Add(RetryWindow).UtcTicks;
        var primaryFailure = TryPublish(databasePath, path, reason, holders, deadline, ownedExitConfirmed);
        if (primaryFailure is null)
            return;

        var fallbackFailure = TryPublish(_fallbackDatabasePath, path, reason, holders, deadline, ownedExitConfirmed);
        if (fallbackFailure is null)
        {
            Trace.TraceWarning($"Acceptance stream retained at {path}: {reason} " +
                $"Recorded in fallback cleanup ledger after the primary write failed: {primaryFailure.Message}");
            return;
        }

        var failures = $"Primary: {primaryFailure.Message} Fallback: {fallbackFailure.Message}";
        if (recoveryDatabasePath is not null)
        {
            var recoveryFailure = TryPublish(recoveryDatabasePath, path, reason, holders, deadline, ownedExitConfirmed);
            if (recoveryFailure is null)
            {
                Trace.TraceWarning($"Acceptance stream retained at {path}: {reason} " +
                    $"Recorded in recovery cleanup ledger after the build-root writes failed. {failures}");
                return;
            }
            failures += $" Recovery: {recoveryFailure.Message}";
        }
        Trace.TraceError($"Acceptance stream retained at {path}: {reason} Holders: {holders}. " +
            $"No cleanup ledger accepted the record. {failures}");
    }

    private static Exception? TryPublish(
        string storePath, string path, string reason, string holders, long deadline, bool ownedExitConfirmed)
    {
        try
        {
            Publish(storePath, path, reason, holders, deadline, ownedExitConfirmed);
            return null;
        }
        catch (Exception exception) when (IsStoreUnavailable(exception))
        {
            return exception;
        }
    }

    private static void Publish(
        string storePath, string path, string reason, string holders, long deadline, bool ownedExitConfirmed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
        using var connection = Open(storePath, defaultTimeoutSeconds: 1);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO stream_cleanup (path, state, deadline_utc_ticks, reason, holders, owned_exit_confirmed)
            VALUES ($path, 'Pending', $deadline, $reason, $holders, $ownedExitConfirmed)
            ON CONFLICT (path) DO NOTHING
            """;
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$deadline", deadline);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$holders", holders);
        command.Parameters.AddWithValue("$ownedExitConfirmed", ownedExitConfirmed);
        command.ExecuteNonQuery();
    }

    internal void Sweep(DateTimeOffset now)
    {
        if (recoveryDatabasePath is not null)
            SweepStore(recoveryDatabasePath, now);
        SweepStore(_fallbackDatabasePath, now);
        SweepStore(databasePath, now);
    }

    private static void SweepStore(string storePath, DateTimeOffset now)
    {
        try
        {
            SweepPending(storePath, now);
        }
        catch (Exception exception) when (IsStoreUnavailable(exception))
        {
            Trace.TraceWarning($"Acceptance stream cleanup sweep could not process {storePath}: {exception.Message}");
        }
    }

    private static void SweepPending(string storePath, DateTimeOffset now)
    {
        if (!File.Exists(storePath))
            return;

        using var connection = Open(storePath);
        using var transaction = connection.BeginTransaction(deferred: false);
        var pending = new List<(string Path, long Deadline, string Holders, bool OwnedExitConfirmed)>();
        using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = """
                SELECT path, deadline_utc_ticks, holders, owned_exit_confirmed
                FROM stream_cleanup WHERE state = 'Pending'
                """;
            using var reader = query.ExecuteReader();
            while (reader.Read())
                pending.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetBoolean(3)));
        }

        foreach (var (path, deadline, previousHolders, ownedExitConfirmed) in pending)
        {
            var failure = ownedExitConfirmed ? TryDelete(path) : UnconfirmedExitReason;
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

    private static bool IsStoreUnavailable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or SqliteException;

    private static SqliteConnection Open(string storePath, int? defaultTimeoutSeconds = null)
    {
        var connection = SqliteStoreConnectionPolicy.Open(storePath, readOnly: false,
            SqliteStoreDurability.Strict, foreignKeys: false, operationTag: "acceptance-stream-cleanup",
            busyTimeoutMilliseconds: defaultTimeoutSeconds * 1000 ?? SqliteStoreConnectionPolicy.DefaultBusyTimeoutMilliseconds,
            defaultTimeoutSeconds: defaultTimeoutSeconds);
        try
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS stream_cleanup (
                    path TEXT PRIMARY KEY NOT NULL,
                    state TEXT NOT NULL CHECK (state IN ('Pending', 'Deleted', 'Escalated')),
                    deadline_utc_ticks INTEGER NOT NULL,
                    reason TEXT NOT NULL,
                    holders TEXT NOT NULL,
                    owned_exit_confirmed INTEGER NOT NULL DEFAULT 0 CHECK (owned_exit_confirmed IN (0, 1))
                );
                CREATE INDEX IF NOT EXISTS stream_cleanup_pending ON stream_cleanup (path) WHERE state = 'Pending';
                """;
            command.ExecuteNonQuery();
            // Existing rows have no stored proof of owned exit and must default to unconfirmed.
            command.CommandText = "SELECT 1 FROM pragma_table_info('stream_cleanup') WHERE name = 'owned_exit_confirmed'";
            if (command.ExecuteScalar() is null)
            {
                command.CommandText = """
                    ALTER TABLE stream_cleanup ADD COLUMN
                    owned_exit_confirmed INTEGER NOT NULL DEFAULT 0 CHECK (owned_exit_confirmed IN (0, 1))
                    """;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
