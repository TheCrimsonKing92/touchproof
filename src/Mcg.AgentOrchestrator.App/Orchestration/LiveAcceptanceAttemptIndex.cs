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
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars();

    private readonly string _root;
    private readonly string _path;
    private readonly string _mutexName;

    internal LiveAcceptanceAttemptIndex(string root)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _path = Path.Combine(_root, FileName);
        var lockRoot = OperatingSystem.IsWindows() ? _root.ToUpperInvariant() : _root;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lockRoot)));
        _mutexName = $"Local\\mcg-live-attempt-index-{hash[..24]}";
    }

    internal sealed record Entry(string GoalId, string AttemptId);

    // A fresh revision on every publication lets a scan or cleanup release the mutex while
    // the coordinator evaluates holder state. A superseded scan cannot replace a newer snapshot.
    internal sealed record Snapshot(int Version, bool Initialized, Guid Revision, Entry[] Entries);

    internal Snapshot? Read()
    {
        try
        {
            return UnderLock(ReadSnapshot);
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
            Publish(current?.Initialized == true, entries);
            publishMetadata();
            return true;
        });
    }

    internal void TryRebuild(Snapshot? observed, Entry[] entries)
    {
        if (!entries.All(IsValid)) return;

        TryUpdate(current =>
        {
            if (current?.Revision == observed?.Revision)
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

    private T UnderLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, _mutexName);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(30)))
                throw new TimeoutException($"Timed out locking acceptance attempt index '{_path}'.");
        }
        catch (AbandonedMutexException)
        {
            // The snapshot is replaced atomically even if the previous owner crashed.
        }

        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }
}
