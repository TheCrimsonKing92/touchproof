using System.IO.Compression;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Disposable acceleration data: every miss uses the canonical snapshot projection.
internal static class ProviderHoldSeedEvidenceStore
{
    internal const int FormatVersion = 3;
    private const int BackfillJsonByteLimit = 4 * 1024 * 1024;

    // Snapshot writers advance version/updated_at; archiving and recompression change archive metadata.
    // Keep this expression identical for cache validation and the atomic snapshot/marker read.
    internal static string MarkerSql(bool hasArchive) =>
        "CAST(g.version AS TEXT) || '|' || g.updated_at || '|' || " +
        (hasArchive ? "COALESCE(a.archived_at, '') || '|' || COALESCE(typeof(a.snapshot_json), '')" : "'|null'");

    internal static async Task<bool> HasArchiveAsync(SqliteConnection connection, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'goal_snapshot_archive'";
        return (long)(await command.ExecuteScalarAsync(token))! != 0;
    }

    internal static async Task<ProviderHoldIndexRead?> TryReadIndexedAsync(SqliteConnection connection,
        string snapshotPath, IReadOnlyCollection<GoalId> ids, bool waitForIndex, JsonSerializerOptions options,
        Action<GoalSnapshotReadObservation>? observer, CancellationToken token)
    {
        if (ProviderHoldIndexPass.Current is not { } pass ||
            ProviderHoldIndexStamp.TryRead(connection, token) is { IsValid: true } ||
            !await HasArchiveAsync(connection, token))
            return null;

        await using var archived = connection.CreateCommand();
        archived.CommandText = "SELECT EXISTS (SELECT 1 FROM goal_snapshot_archive)";
        if ((long)(await archived.ExecuteScalarAsync(token))! == 0)
            return null;

        try
        {
            return await pass.ReadAsync(connection, snapshotPath, ids, waitForIndex, options, observer, token);
        }
        catch (Exception exception) when (!waitForIndex &&
            exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            // A non-waiting read can still project canonically if local acceleration is unavailable.
            return null;
        }
    }

    internal static async Task<IReadOnlyList<ProviderUsageGoalEvidence>> ReadAsync(SqliteConnection connection,
        IReadOnlyCollection<GoalId> ids, JsonSerializerOptions options, CancellationToken cancellationToken,
        Action<GoalSnapshotReadObservation>? observer = null)
    {
        if (ids.Count == 0) return [];
        var result = new Dictionary<string, ProviderUsageGoalEvidence>(StringComparer.Ordinal);
        try
        {
            await using var command = connection.CreateCommand();
            // An observing caller may already have pinned the database snapshot.
            using var snapshot = command.Transaction is null ? connection.BeginTransaction(deferred: true) : null;
            command.Transaction ??= snapshot;
            if (ProviderHoldIndexStamp.TryRead(connection, cancellationToken) is { IsValid: true })
            {
                var hasArchive = await HasArchiveAsync(connection, cancellationToken);
                command.CommandText = $"""
                    SELECT g.id, e.evidence_json FROM goals g
                    {(hasArchive ? "LEFT JOIN goal_snapshot_archive a ON a.goal_id = g.id" : "")}
                    JOIN provider_hold_seed_evidence e ON e.goal_id = g.id
                    WHERE g.id IN (SELECT value FROM json_each($ids))
                        AND e.format_version = $version AND e.marker = {MarkerSql(hasArchive)}
                    ORDER BY g.id
                    """;
                command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids.Select(id => id.Value)));
                command.Parameters.AddWithValue("$version", FormatVersion);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var id = reader.GetString(0);
                    if (TryDecode(id, reader.GetValue(1), options) is { } evidence)
                        result[id] = evidence;
                }
            }
        }
        catch (SqliteException) { result.Clear(); } // Missing/unreadable table: project every candidate.

        var missing = ids.Where(id => !result.ContainsKey(id.Value)).ToArray();
        var writes = new List<(ProviderUsageGoalEvidence Evidence, string Marker)>();
        try
        {
            var projected = await ProviderHoldSeedEvidenceReader.ReadSnapshotsAsync(connection, missing, options,
                cancellationToken, observer, (evidence, marker) => writes.Add((evidence, marker)));
            foreach (var evidence in projected) result[evidence.GoalId] = evidence;
        }
        finally
        {
            // ReadSnapshotsAsync has disposed its reader, including when a later snapshot failed.
            // Preserve successful projections without ever caching a failed one.
            await TryWriteAsync(connection, writes, options, cancellationToken);
        }
        return result.Values.OrderBy(evidence => evidence.GoalId, StringComparer.Ordinal).ToArray();
    }

    internal static ProviderUsageGoalEvidence? TryDecode(string id, object value, JsonSerializerOptions options)
    {
        if (value is not byte[] payload) return null;
        try
        {
            using var stream = GoalSnapshotArchiveCodec.OpenDecodedStream(payload)!;
            var evidence = JsonSerializer.Deserialize<ProviderUsageGoalEvidence>(stream, options);
            if (evidence is not null && evidence.GoalId == id && evidence.Tasks is not null &&
                evidence.Timeline is not null && evidence.Tasks.All(task => task is not null &&
                    GoalTaskHistoryStore.HasUsableCachedHistories(task)) &&
                evidence.Timeline.All(evt => evt is not null && evt.GoalId?.Value == id))
                return evidence;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or
            NotSupportedException or InvalidOperationException)
        { /* Unusable rows are misses, never authoritative evidence. */ }
        return null;
    }

    internal static async Task<bool> HasReadableSchemaAsync(SqliteConnection connection, CancellationToken token)
    {
        var snapshot = connection.BeginTransaction(deferred: true);
        var readable = false;
        try
        {
            if (ProviderHoldIndexStamp.TryRead(connection, token) is not { IsValid: true })
                return false;

            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT count(*) FROM pragma_table_info('provider_hold_seed_evidence')
                WHERE name IN ('goal_id', 'marker', 'format_version', 'evidence_json')
                """;
            readable = (long)(await command.ExecuteScalarAsync(token))! == 4;
            return readable;
        }
        finally
        {
            // Discovery owns this connection. Keep a valid stamp's read view pinned
            // for its subsequent indexed queries, until that connection is disposed.
            if (!readable)
                snapshot.Dispose();
        }
    }

    [StoreSchemaSource("orchestrator-state", "src/Mcg.AgentOrchestrator.Execution/Persistence/ProviderHoldSeedEvidenceStore.cs")]
    internal static async Task CreateSchemaAsync(SqliteConnection connection, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 1;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS provider_hold_seed_evidence (
                goal_id TEXT PRIMARY KEY,
                marker TEXT NOT NULL,
                format_version INTEGER NOT NULL,
                evidence_json TEXT NOT NULL
            )
            """;
        await command.ExecuteNonQueryAsync(token);
        await ProviderHoldIndexStamp.CreateSchemaAsync(connection, token);
    }

    private static async Task TryWriteAsync(SqliteConnection connection,
        IReadOnlyList<(ProviderUsageGoalEvidence Evidence, string Marker)> rows,
        JsonSerializerOptions options, CancellationToken token)
    {
        if (rows.Count == 0 || new SqliteConnectionStringBuilder(connection.ConnectionString).Mode == SqliteOpenMode.ReadOnly)
            return;
        var began = false;
        long? busyTimeout = null;
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 1;
            command.CommandText = "PRAGMA busy_timeout";
            busyTimeout = (long)(await command.ExecuteScalarAsync(token))!;
            command.CommandText = $"PRAGMA busy_timeout={StateDbConnectionFactory.FastFailBusyTimeoutMilliseconds}";
            await command.ExecuteNonQueryAsync(token);
            command.CommandText = "BEGIN IMMEDIATE";
            await command.ExecuteNonQueryAsync(token);
            began = true;
            await CreateSchemaAsync(connection, token);
            await ProviderHoldFactStore.CreateSchemaAsync(connection, token);
            // Every miss has already been projected. Limit optional backfill to a prefix of
            // those misses so large histories can advance the cache over successive starts.
            var remainingJsonBytes = BackfillJsonByteLimit;
            foreach (var (evidence, marker) in rows)
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(evidence, options);
                remainingJsonBytes -= json.Length;
                if (remainingJsonBytes < 0)
                    break;

                await UpsertAsync(command, evidence, marker, json, token);
            }
            command.CommandText = "COMMIT";
            await command.ExecuteNonQueryAsync(token);
            began = false;
        }
        catch (SqliteException) { /* Best effort: the snapshot result remains usable. */ }
        finally
        {
            if (began)
            {
                await using var rollback = connection.CreateCommand();
                rollback.CommandTimeout = 1;
                rollback.CommandText = "ROLLBACK";
                try { await rollback.ExecuteNonQueryAsync(CancellationToken.None); }
                catch (SqliteException) { /* Cache rollback failure must not replace snapshot evidence/failure. */ }
            }
            if (busyTimeout is { } timeout)
            {
                await using var restore = connection.CreateCommand();
                restore.CommandText = $"PRAGMA busy_timeout={timeout.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                try { await restore.ExecuteNonQueryAsync(CancellationToken.None); }
                catch (SqliteException) { /* Best effort, like the cache write itself. */ }
            }
        }
    }

    private static async Task UpsertAsync(SqliteCommand command, ProviderUsageGoalEvidence evidence,
        string marker, byte[] json, CancellationToken token)
    {
        var facts = ProviderHoldFactStore.TryExtract(evidence);
        await UpsertAsync(command, evidence.GoalId, marker, json, token);
        await ProviderHoldFactStore.ReplaceAsync(command, evidence.GoalId, marker, facts, token);
    }

    internal static async Task UpsertAsync(SqliteCommand command, string id, string marker, byte[] json,
        CancellationToken token)
    {
        command.CommandText = """
            INSERT INTO provider_hold_seed_evidence (goal_id, marker, format_version, evidence_json)
            VALUES ($id, $marker, $version, $json)
            ON CONFLICT(goal_id) DO UPDATE SET marker = excluded.marker,
                format_version = excluded.format_version, evidence_json = excluded.evidence_json
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$marker", marker);
        command.Parameters.AddWithValue("$version", FormatVersion);
        command.Parameters.AddWithValue("$json", GoalSnapshotArchiveCodec.Encode(json, CompressionLevel.Fastest));
        await command.ExecuteNonQueryAsync(token);
        await ProviderHoldIndexStamp.AdvanceAsync(command.Connection!, token);
    }
}
