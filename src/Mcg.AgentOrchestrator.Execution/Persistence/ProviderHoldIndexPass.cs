using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class ProviderHoldIndexPass
{
    // Bump when the cache row layout or canonical projection semantics change.
    internal const int IndexVersion = 1;
    internal const int BatchPayloadByteBudget = 4 * 1024 * 1024;
    internal const int DefaultEntryLimit = 32;

    private static readonly ConcurrentDictionary<string, CacheUse> Caches =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly AsyncLocal<ProviderHoldIndexPass?> Scoped = new();
    private static ProviderHoldIndexPass? _default = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Mcg.AgentOrchestrator", "provider-hold-index"));

    private readonly int _entryLimit;
    private readonly int _batchBudget;
    private readonly int _version;
    private readonly CacheUse _cache;
    private int _runCount;
    private int _sharedRunJoinCount;

    internal ProviderHoldIndexPass(string directory, int entryLimit = DefaultEntryLimit,
        int batchBudget = BatchPayloadByteBudget, int version = IndexVersion)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(entryLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchBudget);
        _entryLimit = entryLimit;
        _batchBudget = batchBudget;
        _version = version;
        CachePath = Path.Combine(Path.GetFullPath(directory), "provider-hold-index.db");
        _cache = Caches.GetOrAdd(CachePath, _ => new());
    }

    internal string CachePath { get; }
    internal int RunCount => Volatile.Read(ref _runCount);
    internal int SharedRunJoinCount => Volatile.Read(ref _sharedRunJoinCount);
    internal Func<IReadOnlyList<GoalId>, Task>? BeforeBatch { get; init; }
    internal static ProviderHoldIndexPass? Current => Scoped.Value ?? Volatile.Read(ref _default);

    internal static void DisableDefaultForTests() => Volatile.Write(ref _default, null);

    internal static IDisposable Use(ProviderHoldIndexPass pass)
    {
        var scope = new Scope(Scoped.Value);
        Scoped.Value = pass;
        return scope;
    }

    internal async Task RunAsync(string snapshotPath, CancellationToken token, int? stopAfterBatches = null)
    {
        if (stopAfterBatches is { } batchCount)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchCount);
        using var source = OpenSnapshot(snapshotPath);
        var identity = Identify(snapshotPath, token);
        var total = await CountArchivesAsync(source, token);
        using var use = Acquire(identity.Hash);
        await Start(use, identity, total, SqliteOrchestratorStateRepository.HistorySerializerOptions,
            stopAfterBatches).WaitAsync(token);
    }

    internal async Task<ProviderHoldIndexRead> ReadAsync(SqliteConnection source, string snapshotPath,
        IReadOnlyCollection<GoalId> ids, bool waitForIndex, JsonSerializerOptions options,
        Action<GoalSnapshotReadObservation>? observer, CancellationToken token)
    {
        var identity = Identify(snapshotPath, token);
        using var use = Acquire(identity.Hash);
        using var cache = OpenCache();
        var (entry, rows) = ReadCache(cache, use.Key, ids, options);
        ProviderHoldIndexPending? pending = null;
        if (entry is not { Complete: true })
        {
            var total = entry?.Total ?? await CountArchivesAsync(source, token);
            var run = Start(use, identity, total, options);
            if (waitForIndex)
            {
                await run.WaitAsync(token);
                (entry, rows) = ReadCache(cache, use.Key, ids, options);
                if (entry is not { Complete: true })
                    throw new InvalidOperationException("The provider hold index run did not complete.");
            }
            else
                pending = new(entry?.Indexed ?? 0, total);
        }

        var missing = ids.Where(id => !rows.ContainsKey(id.Value)).ToArray();
        if (missing.Length != 0)
        {
            // Completed entries cover every archived id. Any remaining ids refer to live goals
            // or to goals absent from this snapshot.
            var projected = await ProviderHoldSeedEvidenceReader.ReadSnapshotsAsync(source, missing, options, token, observer);
            foreach (var evidence in projected)
                rows.Add(evidence.GoalId, evidence);
        }
        return new(rows.Values.OrderBy(row => row.GoalId, StringComparer.Ordinal).ToArray(), pending);
    }

    private Lease Acquire(string hash)
    {
        var key = new CacheKey(hash, _version);
        lock (_cache)
        {
            if (!_cache.Active.TryGetValue(key, out var active))
                _cache.Active.Add(key, active = new());
            active.Readers++;
            return new(_cache, key, active);
        }
    }

    private Task Start(Lease use, SourceIdentity source, int total, JsonSerializerOptions options,
        int? stopAfterBatches = null)
    {
        lock (_cache)
        {
            if (use.Active.Run is { } run)
            {
                Interlocked.Increment(ref _sharedRunJoinCount);
                return run;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            use.Active.Run = completion.Task;
            _ = Task.Run(async () =>
            {
                Exception? failure = null;
                try
                {
                    await IndexAsync(use.Key, source, total, options, stopAfterBatches);
                }
                catch (Exception exception) { failure = exception; }
                finally
                {
                    lock (_cache)
                    {
                        use.Active.Run = null;
                        _cache.ReleaseIfIdle(use.Key, use.Active);
                        if (failure is null)
                            completion.SetResult();
                        else
                        {
                            completion.SetException(failure);
                            // Background callers do not await the task. Waiters still receive the exception.
                            _ = completion.Task.Exception;
                        }
                    }
                }
            });
            return completion.Task;
        }
    }

    private async Task IndexAsync(CacheKey key, SourceIdentity source, int total,
        JsonSerializerOptions options, int? stopAfterBatches)
    {
        using var cache = OpenCache();
        var entry = await AdmitAsync(cache, key, total);
        if (entry.Complete)
            return;
        Interlocked.Increment(ref _runCount);
        for (var batches = 0; !entry.Complete && batches != stopAfterBatches; batches++)
        {
            IReadOnlyList<ProviderUsageGoalEvidence> evidence;
            GoalId[] ids;
            using (var snapshot = OpenSnapshot(source.Path))
            {
                using var transaction = snapshot.BeginTransaction(deferred: true);
                EnsureSourceUnchanged(source);
                ids = ReadBatch(snapshot, entry.Cursor);
                if (ids.Length == 0)
                    throw new InvalidDataException("The provider hold index cursor ended before the archive count.");
                if (BeforeBatch is { } beforeBatch)
                    await beforeBatch(ids);
                evidence = await ProviderHoldSeedEvidenceReader.ReadSnapshotsAsync(snapshot, ids, options, CancellationToken.None);
                if (!ids.Select(id => id.Value).SequenceEqual(evidence.Select(row => row.GoalId)))
                    throw new InvalidDataException("Provider hold index projection did not cover its archive batch.");
            }
            EnsureSourceUnchanged(source);
            entry = CommitBatch(cache, entry, ids[^1].Value, evidence, options);
        }
    }

    private GoalId[] ReadBatch(SqliteConnection source, string cursor)
    {
        using var command = source.CreateCommand();
        command.CommandText = """
            SELECT goal_id, length(CAST(snapshot_json AS BLOB)) FROM goal_snapshot_archive
            WHERE goal_id > $cursor ORDER BY goal_id
            """;
        command.Parameters.AddWithValue("$cursor", cursor);
        using var reader = command.ExecuteReader();
        var ids = new List<GoalId>();
        long remaining = _batchBudget;
        while (reader.Read())
        {
            var size = reader.GetInt64(1);
            if (ids.Count != 0 && size > remaining)
                break;
            ids.Add(new(reader.GetString(0)));
            remaining -= size;
            if (remaining <= 0)
                break;
        }
        return ids.ToArray();
    }

    private async Task<CacheEntry> AdmitAsync(SqliteConnection cache, CacheKey key, int total)
    {
        while (true)
        {
            Task changed;
            lock (_cache)
            {
                using var transaction = cache.BeginTransaction();
                if (ReadEntry(cache, key) is { } existing)
                    return existing;

                using var command = cache.CreateCommand();
                command.CommandText = "SELECT created_seq, snapshot_identity, index_version FROM entries ORDER BY created_seq";
                var entries = new List<(long Sequence, CacheKey Key)>();
                using (var reader = command.ExecuteReader())
                    while (reader.Read())
                        entries.Add((reader.GetInt64(0), new(reader.GetString(1), reader.GetInt32(2))));

                var evictions = Math.Max(0, entries.Count - _entryLimit + 1);
                var victims = entries.Where(entry => !_cache.Active.ContainsKey(entry.Key)).Take(evictions).ToArray();
                if (victims.Length == evictions)
                {
                    command.CommandText = "DELETE FROM entries WHERE created_seq = $sequence";
                    var sequence = command.Parameters.Add("$sequence", SqliteType.Integer);
                    foreach (var victim in victims)
                    {
                        sequence.Value = victim.Sequence;
                        command.ExecuteNonQuery();
                    }

                    command.Parameters.Clear();
                    command.CommandText = """
                        INSERT INTO entries (snapshot_identity, index_version, goals_total)
                        VALUES ($identity, $version, $total) RETURNING created_seq
                        """;
                    BindKey(command, key);
                    command.Parameters.AddWithValue("$total", total);
                    var inserted = (long)command.ExecuteScalar()!;
                    transaction.Commit();
                    return new(inserted, total, 0, "");
                }
                changed = _cache.Changed.Task;
            }
            await changed;
        }
    }

    private static CacheEntry CommitBatch(SqliteConnection cache, CacheEntry entry, string cursor,
        IReadOnlyList<ProviderUsageGoalEvidence> evidence, JsonSerializerOptions options)
    {
        var next = entry with { Indexed = entry.Indexed + evidence.Count, Cursor = cursor };
        if (next.Indexed > next.Total)
            throw new InvalidDataException("The provider hold index exceeded its archive count.");

        var encoded = evidence.Select(row => (row.GoalId,
            Data: GoalSnapshotArchiveCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(row, options), CompressionLevel.Fastest)))
            .ToArray();
        using var transaction = cache.BeginTransaction();
        using var command = cache.CreateCommand();
        command.CommandText = """
            UPDATE entries SET goals_indexed = $indexed, last_goal_id = $cursor
            WHERE created_seq = $sequence AND goals_indexed = $previous
            """;
        command.Parameters.AddWithValue("$sequence", entry.Sequence);
        command.Parameters.AddWithValue("$previous", entry.Indexed);
        command.Parameters.AddWithValue("$indexed", next.Indexed);
        command.Parameters.AddWithValue("$cursor", cursor);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("The provider hold index cursor changed during projection.");

        command.Parameters.Clear();
        command.CommandText = "INSERT INTO rows (entry_seq, goal_id, evidence) VALUES ($sequence, $goal, $evidence)";
        command.Parameters.AddWithValue("$sequence", entry.Sequence);
        var goal = command.Parameters.Add("$goal", SqliteType.Text);
        var data = command.Parameters.Add("$evidence", SqliteType.Blob);
        foreach (var row in encoded)
        {
            goal.Value = row.GoalId;
            data.Value = row.Data;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return next;
    }

    private static (CacheEntry? Entry, Dictionary<string, ProviderUsageGoalEvidence> Rows) ReadCache(
        SqliteConnection cache, CacheKey key, IReadOnlyCollection<GoalId> ids, JsonSerializerOptions options)
    {
        using var transaction = cache.BeginTransaction(deferred: true);
        var entry = ReadEntry(cache, key);
        var rows = new Dictionary<string, ProviderUsageGoalEvidence>(StringComparer.Ordinal);
        if (entry is not null && ids.Count != 0)
        {
            using var command = cache.CreateCommand();
            command.CommandText = """
                SELECT goal_id, evidence FROM rows WHERE entry_seq = $sequence
                    AND goal_id IN (SELECT value FROM json_each($ids))
                """;
            command.Parameters.AddWithValue("$sequence", entry.Sequence);
            command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids.Select(id => id.Value)));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                rows.Add(id, ProviderHoldSeedEvidenceStore.TryDecode(id, reader.GetValue(1), options)
                    ?? throw new InvalidDataException("Invalid cached provider hold evidence."));
            }
        }
        return (entry, rows);
    }

    private static CacheEntry? ReadEntry(SqliteConnection cache, CacheKey key)
    {
        using var command = cache.CreateCommand();
        command.CommandText = """
            SELECT created_seq, goals_total, goals_indexed, last_goal_id FROM entries
            WHERE snapshot_identity = $identity AND index_version = $version
            """;
        BindKey(command, key);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3)) : null;
    }

    private static void BindKey(SqliteCommand command, CacheKey key)
    {
        command.Parameters.AddWithValue("$identity", key.Identity);
        command.Parameters.AddWithValue("$version", key.Version);
    }

    private SqliteConnection OpenCache()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        var builder = new SqliteConnectionStringBuilder { DataSource = CachePath, ForeignKeys = true, Pooling = false };
        var cache = new SqliteConnection(builder.ConnectionString);
        try
        {
            cache.Open();
            lock (_cache)
            {
                if (!_cache.Initialized)
                {
                    using var command = cache.CreateCommand();
                    command.CommandText = """
                        CREATE TABLE IF NOT EXISTS entries (
                            created_seq INTEGER PRIMARY KEY AUTOINCREMENT,
                            snapshot_identity TEXT NOT NULL,
                            index_version INTEGER NOT NULL,
                            goals_total INTEGER NOT NULL,
                            goals_indexed INTEGER NOT NULL DEFAULT 0,
                            last_goal_id TEXT NOT NULL DEFAULT '',
                            UNIQUE (snapshot_identity, index_version)
                        );
                        CREATE TABLE IF NOT EXISTS rows (
                            entry_seq INTEGER NOT NULL REFERENCES entries(created_seq) ON DELETE CASCADE,
                            goal_id TEXT NOT NULL,
                            evidence BLOB NOT NULL,
                            PRIMARY KEY (entry_seq, goal_id)
                        ) WITHOUT ROWID;
                        """;
                    command.ExecuteNonQuery();
                    _cache.Initialized = true;
                }
            }
            return cache;
        }
        catch
        {
            cache.Dispose();
            throw;
        }
    }

    private static SqliteConnection OpenSnapshot(string path) =>
        StateDbConnectionFactory.Open(path, StateDbConnectionProfile.OfflineCopyRead);

    private static async Task<int> CountArchivesAsync(SqliteConnection source, CancellationToken token)
    {
        if (!await ProviderHoldSeedEvidenceStore.HasArchiveAsync(source, token))
            return 0;
        using var command = source.CreateCommand();
        command.CommandText = "SELECT count(*) FROM goal_snapshot_archive";
        return checked((int)(long)(await command.ExecuteScalarAsync(token))!);
    }

    private SourceIdentity Identify(string path, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        if (Caches.Comparer.Equals(path, CachePath))
            throw new IOException("The provider hold cache must be separate from the snapshot.");
        var database = FileState.Read(path);
        var wal = FileState.Read(path + "-wal");
        token.ThrowIfCancellationRequested();
        lock (_cache)
            if (_cache.Identities.TryGetValue(path, out var known) && known.Database == database && known.Wal == wal)
                return known;

        var hash = HashFile(path);
        if (wal.Length > 0)
            hash += "." + HashFile(path + "-wal");
        var source = new SourceIdentity(path, database, wal, hash);
        EnsureSourceUnchanged(source);
        token.ThrowIfCancellationRequested();
        lock (_cache)
        {
            if (_cache.Identities.Count == DefaultEntryLimit)
                _cache.Identities.Clear();
            _cache.Identities[path] = source;
        }
        return source;
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void EnsureSourceUnchanged(SourceIdentity source)
    {
        if (FileState.Read(source.Path) != source.Database || FileState.Read(source.Path + "-wal") != source.Wal)
            throw new IOException("The provider hold snapshot changed during indexing.");
    }

    private readonly record struct CacheKey(string Identity, int Version);
    private sealed record CacheEntry(long Sequence, int Total, int Indexed, string Cursor)
    {
        internal bool Complete => Indexed == Total;
    }

    private sealed record SourceIdentity(string Path, FileState Database, FileState Wal, string Hash);
    private readonly record struct FileState(long Length, DateTime LastWriteUtc)
    {
        internal static FileState Read(string path)
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length != 0 ? new(info.Length, info.LastWriteTimeUtc) : default;
        }
    }

    private sealed class CacheUse
    {
        internal bool Initialized { get; set; }
        internal Dictionary<CacheKey, ActiveEntry> Active { get; } = new();
        internal Dictionary<string, SourceIdentity> Identities { get; } = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        internal TaskCompletionSource Changed { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void ReleaseIfIdle(CacheKey key, ActiveEntry active)
        {
            if (active.Readers != 0 || active.Run is not null)
                return;
            Active.Remove(key);
            Changed.SetResult();
            Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class ActiveEntry
    {
        internal int Readers { get; set; }
        internal Task? Run { get; set; }
    }

    private sealed class Lease(CacheUse cache, CacheKey key, ActiveEntry active) : IDisposable
    {
        internal CacheKey Key { get; } = key;
        internal ActiveEntry Active { get; } = active;

        public void Dispose()
        {
            lock (cache)
            {
                Active.Readers--;
                cache.ReleaseIfIdle(Key, Active);
            }
        }
    }

    private sealed class Scope(ProviderHoldIndexPass? previous) : IDisposable
    {
        public void Dispose() => Scoped.Value = previous;
    }
}

internal sealed record ProviderHoldIndexPending(int GoalsIndexed, int GoalsTotal);

internal sealed record ProviderHoldIndexRead(
    IReadOnlyList<ProviderUsageGoalEvidence> Evidence, ProviderHoldIndexPending? Pending = null);
