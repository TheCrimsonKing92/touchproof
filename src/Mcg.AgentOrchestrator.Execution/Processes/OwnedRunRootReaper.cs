using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum OwnedRunRootOwnerLiveness
{
    Live,
    Gone,
    Mismatched,
    Unknown
}

internal sealed record OwnedRunRootOwnerInspection(
    OwnedRunRootOwnerLiveness Liveness,
    string Evidence,
    SpawnProcessIdentity? ObservedOwner = null);

internal interface IOwnedRunRootProcessInspector
{
    OwnedRunRootOwnerInspection Inspect(SpawnProcessIdentity recordedOwner);
    IDisposable? WatchForExit(SpawnProcessIdentity owner, Action onExited) => null;
}

internal interface IOwnedRunRootFileSystem
{
    bool DirectoryExists(string path);
    bool IsDirectoryAbsent(string path);
    void DeleteDirectory(string path);
    DateTimeOffset? GetLastWriteTimeUtc(string path) =>
        Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path) : null;
}

internal interface IOwnedRunRootDirectoryEnumerator
{
    OwnedRunRootDirectoryPage EnumerateBuildRoots(string storageRoot, int afterIndex, int maxRoots);
}

internal sealed record OwnedRunRootDirectoryPage(IReadOnlyList<string> Roots, int NextCursor);

internal sealed record OwnedRunRootRegistrySnapshot(string Revision, DateTimeOffset? NextRetry)
{
    internal long RewindCursor(long cursor, string previousRevision)
    {
        if (Revision == previousRevision)
            return cursor;

        using var previous = JsonDocument.Parse(previousRevision);
        using var current = JsonDocument.Parse(Revision);
        var previousRows = previous.RootElement.EnumerateArray();
        var hasPreviousRow = previousRows.MoveNext();
        // Both revisions are ordered by id. Rows removed during cleanup can be skipped.
        // A completed scan has no upper cursor bound when locating the next change.
        foreach (var row in current.RootElement.EnumerateArray())
        {
            var id = row[0].GetInt64();
            if (cursor != 0 && id > cursor)
                break;

            while (hasPreviousRow && previousRows.Current[0].GetInt64() < id)
                hasPreviousRow = previousRows.MoveNext();

            if (!hasPreviousRow || !JsonElement.DeepEquals(previousRows.Current, row))
                return id - 1;
        }

        return cursor;
    }
}

internal sealed class OwnedRunRootRegistryChangeReader(string dbPath)
{
    internal OwnedRunRootRegistrySnapshot Read(DotnetBuildStorageRoot storageRoot, DateTimeOffset retryAcknowledgedThrough)
    {
        using var connection = StateDbConnectionFactory.Open(dbPath, StateDbConnectionProfile.QueryOnlyRead);
        connection.CreateFunction<string, bool>("in_storage_root", storageRoot.ContainsPath, isDeterministic: true);
        using var command = connection.CreateCommand();
        // Compare ordered registration and release data exactly. Retention and cleanup
        // failure bookkeeping are excluded from the revision. Failures schedule a deadline.
        command.CommandText = """
            SELECT '[' || COALESCE(group_concat(json_array(id, purpose, owner_process_id, owner_process_started_at,
                                                           owner_process_image_path, released_at, release_outcome)
                                                ORDER BY id), '') || ']',
                   MIN(CASE WHEN cleanup_state = $blocked AND next_attempt_after > $through
                                 AND in_storage_root(canonical_path) THEN next_attempt_after END)
            FROM owned_roots
            WHERE cleanup_state IN ($pending, $released, $blocked)
            """;
        command.Parameters.AddWithValue("$pending", OwnedRunRootCleanupState.Pending.ToString());
        command.Parameters.AddWithValue("$released", OwnedRunRootCleanupState.Released.ToString());
        command.Parameters.AddWithValue("$blocked", OwnedRunRootCleanupState.Blocked.ToString());
        command.Parameters.AddWithValue("$through", retryAcknowledgedThrough.ToString("O", CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        reader.Read();
        return new(reader.GetString(0),
            reader.IsDBNull(1) ? null : DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind));
    }
}

internal sealed record OwnedRunRootReapResult(
    int ProcessedCount,
    int RemovedCount,
    int RetainedCount,
    int FailedCount,
    long NextCursor);

internal sealed class OwnedRunRootReaper(
    IOwnedRunRootStore store,
    DotnetBuildStorageRoot storageRoot,
    TimeProvider timeProvider,
    IOwnedRunRootProcessInspector processInspector,
    IOwnedRunRootFileSystem fileSystem,
    TimeSpan retryBackoff)
{
    public OwnedRunRootReapResult Reap(long afterId, int maxRoots)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterId);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRoots, 1);
        var now = timeProvider.GetUtcNow();
        var entries = store.ReadBatch(afterId, maxRoots, now, storageRoot);
        var removed = 0;
        var retained = 0;
        var failed = 0;

        foreach (var entry in entries)
        {
            if (!storageRoot.ContainsPath(entry.CanonicalPath))
            {
                RecordFailure(entry, "registered path is outside the configured build storage root", now);
                failed++;
                continue;
            }

            var releasedAttempt = entry.Purpose == OwnedRunRootPurpose.RunAttempt && entry.ReleasedAt is not null;
            if (!releasedAttempt)
            {
                var inspection = processInspector.Inspect(entry.Owner);
                if (inspection.Liveness != OwnedRunRootOwnerLiveness.Gone)
                {
                    store.RecordRetention(entry.CanonicalPath, inspection.Evidence, now);
                    retained++;
                    continue;
                }
            }

            try
            {
                if (fileSystem.DirectoryExists(entry.CanonicalPath))
                    fileSystem.DeleteDirectory(entry.CanonicalPath);
                store.MarkRemoved(entry.CanonicalPath, now);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecordFailure(entry, $"{ex.GetType().Name}: {ex.Message}", now);
                failed++;
            }
        }

        var nextCursor = entries.Count < maxRoots || entries.Count == 0
            ? 0
            : Math.Max(afterId, entries.Max(entry => entry.Id));
        return new OwnedRunRootReapResult(entries.Count, removed, retained, failed, nextCursor);
    }

    private void RecordFailure(OwnedRunRootEntry entry, string evidence, DateTimeOffset now) =>
        store.MarkCleanupFailure(entry.CanonicalPath, evidence, now.Add(retryBackoff), now);
}

internal sealed record OwnedRunRootObservationResult(
    int ExaminedCount,
    IReadOnlyList<string> UnregisteredRoots,
    int NextCursor);

internal sealed class OwnedRunRootObservationLedger
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reported =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public bool TryMarkReported(string canonicalPath) => _reported.TryAdd(canonicalPath, 0);
}

internal sealed class OwnedRunRootObserver(
    IOwnedRunRootStore store,
    DotnetBuildStorageRoot storageRoot,
    IOwnedRunRootDirectoryEnumerator directoryEnumerator,
    OwnedRunRootObservationLedger? ledger = null)
{
    public OwnedRunRootObservationResult ObserveUnregisteredRoots(int afterIndex, int maxRoots)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterIndex);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRoots, 1);
        var page = directoryEnumerator.EnumerateBuildRoots(storageRoot.RootPath, afterIndex, maxRoots);
        var canonicalPaths = page.Roots
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .ToArray();
        var registered = store.ReadRegisteredPaths(canonicalPaths);
        var unregistered = canonicalPaths
            .Where(path => !registered.Contains(path) && (ledger?.TryMarkReported(path) ?? true))
            .Select(path => $"observe-only unregistered build root: {path}")
            .ToArray();
        return new OwnedRunRootObservationResult(canonicalPaths.Length, unregistered, page.NextCursor);
    }
}

internal sealed class SystemOwnedRunRootProcessInspector : IOwnedRunRootProcessInspector
{
    public OwnedRunRootOwnerInspection Inspect(SpawnProcessIdentity recordedOwner)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(recordedOwner.ProcessId);
            if (process.HasExited)
            {
                return new OwnedRunRootOwnerInspection(
                    OwnedRunRootOwnerLiveness.Gone,
                    $"owner pid={recordedOwner.ProcessId} has exited");
            }

            if (!SpawnProcessIdentityReader.TryRead(process, out var observed))
            {
                return new OwnedRunRootOwnerInspection(
                    OwnedRunRootOwnerLiveness.Unknown,
                    $"owner pid={recordedOwner.ProcessId} identity could not be read");
            }

            if (observed.StartedAt != recordedOwner.StartedAt)
            {
                return new OwnedRunRootOwnerInspection(
                    OwnedRunRootOwnerLiveness.Mismatched,
                    $"owner pid={recordedOwner.ProcessId} start-time mismatch recorded={recordedOwner.StartedAt:O} observed={observed.StartedAt:O}",
                    observed);
            }

            if (!PathsEqual(observed.ImagePath, recordedOwner.ImagePath))
            {
                return new OwnedRunRootOwnerInspection(
                    OwnedRunRootOwnerLiveness.Mismatched,
                    $"owner pid={recordedOwner.ProcessId} image mismatch recorded={recordedOwner.ImagePath} observed={observed.ImagePath}",
                    observed);
            }

            return new OwnedRunRootOwnerInspection(
                OwnedRunRootOwnerLiveness.Live,
                $"owner pid={recordedOwner.ProcessId} identity matches started_at={recordedOwner.StartedAt:O} image={observed.ImagePath}");
        }
        catch (ArgumentException)
        {
            return new OwnedRunRootOwnerInspection(
                OwnedRunRootOwnerLiveness.Gone,
                $"owner pid={recordedOwner.ProcessId} does not exist");
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return new OwnedRunRootOwnerInspection(
                OwnedRunRootOwnerLiveness.Unknown,
                $"owner pid={recordedOwner.ProcessId} could not be verified ({ex.GetType().Name})");
        }
        finally
        {
            process?.Dispose();
        }
    }

    public IDisposable? WatchForExit(SpawnProcessIdentity owner, Action onExited) =>
        WatchForExit(owner, onExited, Process.GetProcessById);

    internal static IDisposable? WatchForExit(
        SpawnProcessIdentity owner, Action onExited, Func<int, Process> openProcess)
    {
        Process? process = null;
        var transferred = false;
        var exitSignaled = 0;
        void SignalExit()
        {
            if (Interlocked.Exchange(ref exitSignaled, 1) == 0)
                onExited();
        }

        try
        {
            process = openProcess(owner.ProcessId);
            process.Exited += (_, _) => SignalExit();
            process.EnableRaisingEvents = true;
            if (process.HasExited || process.StartTime.ToUniversalTime() != owner.StartedAt.UtcDateTime)
            {
                SignalExit();
                return null;
            }

            transferred = true;
            return process;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            SignalExit();
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException)
        {
            return null;
        }
        finally
        {
            if (!transferred)
                process?.Dispose();
        }
    }

    private static bool PathsEqual(string first, string second)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(first),
                Path.GetFullPath(second),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}

internal sealed class SystemOwnedRunRootFileSystem : IOwnedRunRootFileSystem
{
    public bool DirectoryExists(string path) => Directory.Exists(path);

    public bool IsDirectoryAbsent(string path)
    {
        try
        {
            // Directory.Exists also returns false when the path cannot be inspected.
            return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void DeleteDirectory(string path) => RecursiveDirectoryRemoval.Delete(path);
}

internal sealed class SystemOwnedRunRootDirectoryEnumerator : IOwnedRunRootDirectoryEnumerator
{
    public OwnedRunRootDirectoryPage EnumerateBuildRoots(string storageRoot, int afterIndex, int maxRoots)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterIndex);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRoots, 1);
        var page = EnumerateImmediateChildren(Path.Combine(storageRoot, "runs"))
            .Concat(EnumerateImmediateChildren(Path.Combine(storageRoot, "goals")))
            .Skip(afterIndex)
            .Take(maxRoots + 1)
            .ToArray();
        var hasMore = page.Length > maxRoots;
        var roots = hasMore ? page[..maxRoots] : page;
        return new OwnedRunRootDirectoryPage(roots, hasMore ? afterIndex + roots.Length : 0);
    }

    private static IEnumerable<string> EnumerateImmediateChildren(string parent)
    {
        if (!Directory.Exists(parent))
            yield break;

        IEnumerator<string>? enumerator;
        try
        {
            enumerator = Directory.EnumerateDirectories(parent).GetEnumerator();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        using (enumerator)
        {
            while (true)
            {
                string current;
                try
                {
                    if (!enumerator.MoveNext())
                        yield break;
                    current = enumerator.Current;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    yield break;
                }

                yield return current;
            }
        }
    }
}
