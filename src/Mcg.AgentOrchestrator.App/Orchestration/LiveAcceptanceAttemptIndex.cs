using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Attempt metadata owns lifecycle state. This snapshot only registers census candidates.
internal sealed class LiveAcceptanceAttemptIndex
{
    internal const string FileName = "live-attempts.index.json";
    private const int Version = 1;
    private const string MetadataSuffix = ".attempt.json";
    private const string RecoveryRevisionFileName = "revision";
    private const string GoalRecoveryRevisionFileName = FileName + ".recovery-revision";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars();

    private readonly string _root;
    private readonly string _path;
    private readonly string _recoveryDirectory;
    private readonly string _fallbackRecoveryDirectory;
    private readonly string _rootRecoveryDirectory;
    private readonly string _rootRecoveryRevisionPath;
    private readonly string _recoveryParent;
    private readonly string _recoveryDirectoryPrefix;
    private readonly string _mutexName;

    internal LiveAcceptanceAttemptIndex(string root)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _path = Path.Combine(_root, FileName);
        // Keep recovery markers outside the goal directories managed by attempt retention.
        _recoveryDirectory = _root + ".live-index-recovery";
        _fallbackRecoveryDirectory = _root + ".live-index-recovery-fallback";
        _rootRecoveryDirectory = Path.Combine(_root, FileName + ".recovery");
        _rootRecoveryRevisionPath = Path.Combine(_rootRecoveryDirectory, RecoveryRevisionFileName);
        var lockRoot = OperatingSystem.IsWindows() ? _root.ToUpperInvariant() : _root;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lockRoot)));
        _recoveryParent = Path.GetDirectoryName(_root) ?? _root;
        _recoveryDirectoryPrefix = $".live-index-recovery-{hash[..24]}-";
        _mutexName = $"Local\\mcg-live-attempt-index-{hash[..24]}";
    }

    internal sealed record Entry(string GoalId, string AttemptId);

    // A fresh revision on every publication lets a scan or cleanup release the mutex while
    // the coordinator evaluates holder state. A superseded scan cannot replace a newer snapshot.
    internal sealed record Snapshot(int Version, bool Initialized, Guid Revision, Entry[] Entries)
    {
        internal RecoveryState? Recovery { get; init; }
    }

    internal sealed record RecoveryState(
        (Guid? Sibling, Guid? Fallback, Guid? Root) Revisions,
        string[] Directories,
        (string Directory, Guid Revision)[] GoalRevisions);

    internal Snapshot? Read()
    {
        try
        {
            return UnderLock(() =>
            {
                var snapshot = ReadSnapshot();
                if (!Directory.Exists(_recoveryDirectory) && !Directory.Exists(_fallbackRecoveryDirectory) &&
                    !File.Exists(_rootRecoveryRevisionPath) && !FindRecoveryDirectories().Any() &&
                    !FindGoalRecoveryDirectories().Any())
                    return snapshot;

                return UnderRecoveryLock(() =>
                {
                    var recovery = ReadRecoveryState();
                    if (recovery is null) return snapshot;
                    return new Snapshot(Version, false, snapshot?.Revision ?? Guid.Empty, [])
                    {
                        Recovery = recovery
                    };
                });
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return null;
        }
    }

    internal void PublishBeforeFirstMetadata(Entry entry, string path, Action publishMetadata)
    {
        if (!IsValid(entry) || !SamePath(GetMetadataPath(entry), Path.GetFullPath(path)))
            throw new InvalidDataException($"Cannot register acceptance attempt metadata '{path}'.");

        UnderLock(() =>
        {
            var current = ReadSnapshot();
            var entries = current?.Entries.ToHashSet() ?? [];
            entries.Add(entry);
            // An invalid or missing snapshot may have omitted older attempts. The next census
            // must enumerate before it can trust membership, even though this entry is durable.
            try
            {
                Publish(current?.Initialized == true, entries);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
            {
                return PublishWithRecovery(path, publishMetadata);
            }
            publishMetadata();
            return true;
        }, onTimeout: () => PublishWithRecovery(path, publishMetadata));
    }

    internal void TryRebuild(Snapshot? observed, Entry[] entries)
    {
        if (!entries.All(IsValid)) return;

        TryUpdate(current =>
        {
            if (observed?.Recovery is { } recovery)
            {
                if ((current?.Revision ?? Guid.Empty) != observed.Revision) return;
                UnderRecoveryLock(() =>
                {
                    var latest = ReadRecoveryState();
                    if (latest is null || latest.Revisions != recovery.Revisions ||
                        !latest.Directories.SequenceEqual(recovery.Directories) ||
                        !latest.GoalRevisions.SequenceEqual(recovery.GoalRevisions)) return false;
                    Publish(initialized: true, entries);
                    if (recovery.Revisions.Sibling is not null) ClearRecoveryRevision(_recoveryDirectory);
                    if (recovery.Revisions.Fallback is not null) ClearRecoveryRevision(_fallbackRecoveryDirectory);
                    // Another census may have already listed this subdirectory.
                    if (recovery.Revisions.Root is not null) File.Delete(_rootRecoveryRevisionPath);
                    foreach (var directory in recovery.Directories) Directory.Delete(directory);
                    foreach (var (directory, _) in recovery.GoalRevisions)
                        File.Delete(Path.Combine(directory, GoalRecoveryRevisionFileName));
                    return true;
                });
            }
            else if (current?.Revision == observed?.Revision)
                Publish(initialized: true, entries);
            else if (current is { Initialized: false })
                // First publications during the scan may have missed enumeration. Their
                // registrations are durable and may safely outlive this rebuild.
                Publish(initialized: true, entries.Union(current.Entries));
        });
    }

    internal void TryPrune(Snapshot observed, IReadOnlyDictionary<Entry, MetadataStamp?> candidates)
    {
        TryUpdate(current =>
        {
            if (current?.Revision != observed.Revision) return;
            var remaining = observed.Entries.Where(entry =>
                !candidates.TryGetValue(entry, out var stamp) ||
                ReadMetadataStamp(GetMetadataPath(entry)) != stamp).ToArray();
            if (remaining.Length != observed.Entries.Length)
                Publish(initialized: true, remaining);
        });
    }

    internal string GetMetadataPath(Entry entry) =>
        Path.GetFullPath(Path.Combine(_root, entry.GoalId, entry.AttemptId + MetadataSuffix));

    internal readonly record struct MetadataStamp(DateTime LastWriteUtc, long Length);

    internal static MetadataStamp? ReadMetadataStamp(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return new(file.LastWriteTimeUtc, file.Length);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private void TryUpdate(Action<Snapshot?> update)
    {
        try
        {
            UnderLock(() =>
            {
                update(ReadSnapshot());
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // A successful census is still useful. A later one can retry maintenance.
        }
    }

    private Snapshot? ReadSnapshot()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var snapshot = JsonSerializer.Deserialize<Snapshot>(stream, Json);
            return snapshot is { Version: Version, Entries: not null } &&
                   snapshot.Revision != Guid.Empty && snapshot.Entries.All(IsValid) &&
                   snapshot.Entries.Distinct().Count() == snapshot.Entries.Length
                ? snapshot
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private bool IsValid(Entry? entry)
    {
        if (entry is null || !IsValidName(entry.GoalId) || !IsValidName(entry.AttemptId))
            return false;

        var goal = Path.GetFullPath(Path.Combine(_root, entry.GoalId));
        return SamePath(Path.GetDirectoryName(goal), _root) &&
               SamePath(Path.GetDirectoryName(GetMetadataPath(entry)), goal);
    }

    private static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name != "." && !name.EndsWith('.') && !name.EndsWith(' ') &&
        !Path.IsPathRooted(name) && !name.Contains('/') && !name.Contains('\\') &&
        !name.Contains("..", StringComparison.Ordinal) && name.IndexOfAny(InvalidNameCharacters) < 0;

    private static bool SamePath(string? left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private void Publish(bool initialized, IEnumerable<Entry> entries)
    {
        var snapshot = new Snapshot(Version, initialized, Guid.NewGuid(), entries.ToArray());
        AtomicFile.WriteAllBytes(_path, JsonSerializer.SerializeToUtf8Bytes(snapshot, Json), flushToDisk: true);
    }

    private bool PublishWithRecovery(string metadataPath, Action publishMetadata) =>
        UnderRecoveryLock(() =>
        {
            var generation = Guid.NewGuid().ToString("N");
            var revision = Encoding.UTF8.GetBytes(generation);
            if (!TryWriteRecoveryRevision(_recoveryDirectory, revision) &&
                !TryWriteRecoveryRevision(_fallbackRecoveryDirectory, revision) &&
                !TryWriteRecoveryRevision(_rootRecoveryDirectory, revision))
            {
                // If the index and all fixed recovery paths are blocked, a fresh directory
                // name carries the revision without creating a file. Prefer a sibling, then
                // use the attempts root if its parent denies directory creation. The census
                // checks both locations before trusting index membership.
                try
                {
                    CreateRecoveryDirectory(generation);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
                {
                    // A pre-existing goal directory can still accept metadata when both shared
                    // directories deny creation. Record the revision beside that metadata so
                    // other processes see it even after the shared obstructions are removed.
                    if (!TryWriteRecoveryRevision(Path.GetDirectoryName(metadataPath)!, revision, GoalRecoveryRevisionFileName))
                        Trace.TraceWarning($"Could not record recovery for acceptance attempt index '{_path}': {ex.Message}");
                }
            }

            publishMetadata();
            return true;
        });

    private RecoveryState? ReadRecoveryState()
    {
        var sibling = ReadRecoveryRevision(_recoveryDirectory);
        var fallback = ReadRecoveryRevision(_fallbackRecoveryDirectory);
        var root = ReadRecoveryRevision(_rootRecoveryDirectory);
        var directories = FindRecoveryDirectories().Order(StringComparer.Ordinal).ToArray();
        var goalRevisions = new List<(string Directory, Guid Revision)>();
        foreach (var directory in FindGoalRecoveryDirectories().Order(StringComparer.Ordinal))
        {
            if (ReadRecoveryRevision(directory, GoalRecoveryRevisionFileName) is { } revision)
                goalRevisions.Add((directory, revision));
        }
        return sibling is null && fallback is null && root is null && directories.Length == 0 && goalRevisions.Count == 0
            ? null
            : new RecoveryState((sibling, fallback, root), directories, goalRevisions.ToArray());
    }

    private void CreateRecoveryDirectory(string generation)
    {
        var name = _recoveryDirectoryPrefix + generation;
        try
        {
            Directory.CreateDirectory(Path.Combine(_recoveryParent, name));
        }
        catch (Exception ex) when (_recoveryParent != _root &&
                                   ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            Directory.CreateDirectory(Path.Combine(_root, name));
        }
    }

    private IEnumerable<string> FindRecoveryDirectories()
    {
        var pattern = _recoveryDirectoryPrefix + "*";
        var directories = Directory.EnumerateDirectories(_recoveryParent, pattern);
        if (_recoveryParent != _root)
            directories = directories.Concat(Directory.EnumerateDirectories(_root, pattern));
        return directories.Where(IsRecoveryDirectory);
    }

    private IEnumerable<string> FindGoalRecoveryDirectories() =>
        Directory.EnumerateDirectories(_root)
            .Where(directory => File.Exists(Path.Combine(directory, GoalRecoveryRevisionFileName)));

    internal bool IsRecoveryDirectory(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith(_recoveryDirectoryPrefix, OperatingSystem.IsWindows()
                   ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
               Guid.TryParseExact(name.AsSpan(_recoveryDirectoryPrefix.Length), "N", out _);
    }

    private static Guid? ReadRecoveryRevision(string directory, string fileName = RecoveryRevisionFileName)
    {
        if (!Directory.Exists(directory)) return null;
        try
        {
            return Guid.TryParse(File.ReadAllText(Path.Combine(directory, fileName)), out var revision)
                ? revision
                : Guid.Empty;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static bool TryWriteRecoveryRevision(
        string directory, byte[] revision, string fileName = RecoveryRevisionFileName)
    {
        try
        {
            AtomicFile.WriteAllBytes(Path.Combine(directory, fileName), revision, flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return false;
        }
    }

    private static void ClearRecoveryRevision(string directory)
    {
        File.Delete(Path.Combine(directory, RecoveryRevisionFileName));
        Directory.Delete(directory);
    }

    // A timed-out publisher can record recovery without the index lock. Readers and
    // rebuilds take the recovery lock in index-lock order so a scan cannot clear a
    // revision before its metadata write finishes.
    private T UnderRecoveryLock<T>(Func<T> action) => UnderLock(_mutexName + "-recovery", action);

    private T UnderLock<T>(Func<T> action, Func<T>? onTimeout = null) =>
        UnderLock(_mutexName, action, onTimeout);

    private T UnderLock<T>(string mutexName, Func<T> action, Func<T>? onTimeout = null)
    {
        using var mutex = new Mutex(false, mutexName);
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(TimeSpan.FromSeconds(30));
        }
        catch (AbandonedMutexException)
        {
            // The snapshot is replaced atomically even if the previous owner crashed.
            acquired = true;
        }
        if (!acquired)
        {
            if (onTimeout is not null) return onTimeout();
            throw new TimeoutException($"Timed out locking acceptance attempt index '{_path}'.");
        }

        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }
}
