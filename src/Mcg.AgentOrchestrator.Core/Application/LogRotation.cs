using System.Globalization;
using System.Runtime.ExceptionServices;

namespace Mcg.AgentOrchestrator.Core;

internal enum LogRotationState { NotNeeded, Rotated, Failed }

internal readonly record struct LogRotationResult(
    LogRotationState State, string? ArchivePath = null, Exception? Failure = null)
{
    internal void ThrowOnFailure()
    {
        if (Failure is { } failure)
            ExceptionDispatchInfo.Throw(failure);
    }
}

internal static class LogRotation
{
    // Writers hold their existing path-scoped gates across rotation and append.
    internal static LogRotationResult RotateTimestamped(
        string activePath, long maxBytes, Func<DateTimeOffset> timestamp,
        int? keep = null, Action? beforeArchive = null, string? archiveExtension = null,
        Action<string, string>? move = null, Action<string>? delete = null)
    {
        if (!NeedsRotation(activePath, maxBytes))
            return new(LogRotationState.NotNeeded);

        beforeArchive?.Invoke();
        var directory = Path.GetDirectoryName(activePath) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(activePath);
        var stamp = timestamp().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var extension = archiveExtension ?? Path.GetExtension(activePath);
        var archivePath = Path.Combine(directory, $"{stem}-{stamp}{extension}");
        for (var index = 1; File.Exists(archivePath); index++)
            archivePath = Path.Combine(directory, $"{stem}-{stamp}-{index}{extension}");

        return Archive(archivePath, () =>
        {
            if (keep is { } count)
            {
                // Rank the pending archive as if it had moved, but leave the active log in place
                // until pruning the existing archives succeeds.
                var active = new FileInfo(activePath);
                var discardActive = false;
                foreach (var file in TimestampedArchivesToPrune(
                             activePath, count, archiveExtension, (active, Path.GetFileName(archivePath))))
                {
                    if (ReferenceEquals(file, active))
                        discardActive = true;
                    else
                        (delete ?? File.Delete)(file.FullName);
                }

                if (discardActive)
                {
                    File.Delete(activePath);
                    return;
                }
            }

            (move ?? File.Move)(activePath, archivePath);
        });
    }

    internal static LogRotationResult RotateNumbered(
        string activePath, long maxBytes, int keep, Action<string>? delete = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keep);
        if (!NeedsRotation(activePath, maxBytes))
            return new(LogRotationState.NotNeeded);

        var archivePath = NumberedPath(activePath, 1);
        return Archive(archivePath, () =>
        {
            (delete ?? File.Delete)(NumberedPath(activePath, keep));
            for (var index = keep - 1; index >= 1; index--)
            {
                var previous = NumberedPath(activePath, index);
                if (File.Exists(previous))
                    File.Move(previous, NumberedPath(activePath, index + 1));
            }
            File.Move(activePath, archivePath);
        });
    }

    internal static void PruneTimestampedArchives(string activePath, int keep, string? archiveExtension = null)
    {
        foreach (var file in TimestampedArchivesToPrune(activePath, keep, archiveExtension))
        {
            try { file.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static IEnumerable<FileInfo> TimestampedArchivesToPrune(
        string activePath, int keep, string? archiveExtension, (FileInfo File, string ArchiveName)? pending = null)
    {
        var directory = Path.GetDirectoryName(activePath) ?? ".";
        var pattern = $"{Path.GetFileNameWithoutExtension(activePath)}-*{archiveExtension ?? Path.GetExtension(activePath)}";
        var archives = new DirectoryInfo(directory).EnumerateFiles(pattern);
        if (pending is { } archive)
            archives = archives.Append(archive.File);

        return archives.OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => pending is { } candidate && ReferenceEquals(file, candidate.File)
                ? candidate.ArchiveName : file.Name, StringComparer.Ordinal)
            .Skip(Math.Max(0, keep));
    }

    private static bool NeedsRotation(string path, long maxBytes) =>
        maxBytes > 0 && File.Exists(path) && new FileInfo(path).Length >= maxBytes;

    private static string NumberedPath(string path, int index) =>
        path + "." + index.ToString(CultureInfo.InvariantCulture);

    private static LogRotationResult Archive(string archivePath, Action operation)
    {
        try
        {
            operation();
            return new(LogRotationState.Rotated, archivePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(LogRotationState.Failed, Failure: ex);
        }
    }
}
