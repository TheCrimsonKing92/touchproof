using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum SqliteStoreDurability
{
    Strict,
    Relaxed,
    PreserveDefaults
}

internal static class SqliteStoreConnectionPolicy
{
    internal const int DefaultBusyTimeoutMilliseconds = 30_000;
    internal const long JournalSizeLimitBytes = 67_108_864;
    internal static event Action<string, string>? ConnectionOpenedForDiagnostics;
    internal static event Action<SqliteConnection, string, string>? ConnectionConfiguredForDiagnostics;

    // The caller owns the returned connection; initialization failures release it here.
    internal static SqliteConnection Open(
        string databasePath,
        bool readOnly,
        SqliteStoreDurability durability,
        bool foreignKeys,
        string operationTag,
        int busyTimeoutMilliseconds = DefaultBusyTimeoutMilliseconds,
        Action<SqliteConnection>? observe = null,
        SqliteCacheMode cacheMode = SqliteCacheMode.Default,
        bool createIfMissing = true,
        int? defaultTimeoutSeconds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationTag);
        ArgumentOutOfRangeException.ThrowIfNegative(busyTimeoutMilliseconds);
        string? synchronous = durability switch
        {
            SqliteStoreDurability.Strict => "FULL",
            SqliteStoreDurability.Relaxed => "NORMAL",
            SqliteStoreDurability.PreserveDefaults => null,
            _ => throw new ArgumentOutOfRangeException(nameof(durability))
        };

        var writableMode = createIfMissing ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite;
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : writableMode,
            Pooling = false
        };
        if (cacheMode != SqliteCacheMode.Default)
            builder.Cache = cacheMode;
        if (defaultTimeoutSeconds is int timeout)
            builder.DefaultTimeout = timeout;
        var connection = new SqliteConnection(builder.ConnectionString);
        try
        {
            connection.Open();
            observe?.Invoke(connection);
            ExecuteNonQuery(connection, "PRAGMA busy_timeout=" + busyTimeoutMilliseconds.ToString(CultureInfo.InvariantCulture));
            if (!readOnly && synchronous is not null)
            {
                ExecuteNonQuery(connection, "PRAGMA synchronous=" + synchronous);
                ExecuteNonQuery(connection, "PRAGMA journal_size_limit=" + JournalSizeLimitBytes.ToString(CultureInfo.InvariantCulture));
            }
            if (foreignKeys)
                ExecuteNonQuery(connection, "PRAGMA foreign_keys=ON");

            ConnectionOpenedForDiagnostics?.Invoke(operationTag, Path.GetFullPath(databasePath));
            ConnectionConfiguredForDiagnostics?.Invoke(connection, operationTag, Path.GetFullPath(databasePath));
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void ExecuteNonQuery(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
