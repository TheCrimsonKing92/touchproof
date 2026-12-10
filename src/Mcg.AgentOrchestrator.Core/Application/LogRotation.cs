using System.Globalization;
using System.Runtime.ExceptionServices;

namespace Mcg.AgentOrchestrator.Core;

internal enum LogRotationState { NotNeeded, Rotated, Failed }

// ArchivePath is set when the active file was archived, including after best-effort pruning fails.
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
        Action<string, string>? move = null, Action<string>? delete = null,
        bool continueOnPruneDeleteFailure = false)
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
            (move ?? File.Move)(activePath, archivePath);
            if (keep is not { } count)
                return null;

            try
            {
                var expired = TimestampedArchivesToPrune(activePath, count, archiveExtension);
                if (!continueOnPruneDeleteFailure)
                {
                    // If the new archive also expires, delete it last so it is available for rollback.
                    var archiveName = Path.GetFileName(archivePath);
                    expired = expired.OrderBy(file => string.Equals(file.Name, archiveName, StringComparison.Ordinal));
                }
                return DeleteExpiredArchives(expired, delete ?? File.Delete, continueOnPruneDeleteFailure);
            }
            catch (Exception failure) when (!continueOnPruneDeleteFailure &&
                                            failure is IOException or UnauthorizedAccessException)
            {
                try { File.Move(archivePath, activePath); }
                catch (Exception restoreFailure) when (restoreFailure is IOException or UnauthorizedAccessException)
                {
                    failure.Data["ActiveLogRestoreFailure"] = restoreFailure;
                }
                throw;
            }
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
            return null;
        });
    }

    internal static void PruneTimestampedArchives(string activePath, int keep, string? archiveExtension = null)
    {
        _ = DeleteExpiredArchives(TimestampedArchivesToPrune(activePath, keep, archiveExtension),
            File.Delete, continueOnDeleteFailure: true);
    }

    private static Exception? DeleteExpiredArchives(
        IEnumerable<FileInfo> expired, Action<string> delete, bool continueOnDeleteFailure)
    {
        Exception? firstFailure = null;
        foreach (var file in expired)
        {
            try { delete(file.FullName); }
            catch (Exception ex) when (continueOnDeleteFailure && ex is IOException or UnauthorizedAccessException)
            {
                firstFailure ??= ex;
            }
        }
        return firstFailure;
    }

    private static IEnumerable<FileInfo> TimestampedArchivesToPrune(
        string activePath, int keep, string? archiveExtension)
    {
        var directory = Path.GetDirectoryName(activePath) ?? ".";
        var pattern = $"{Path.GetFileNameWithoutExtension(activePath)}-*{archiveExtension ?? Path.GetExtension(activePath)}";
        return new DirectoryInfo(directory).EnumerateFiles(pattern)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.Ordinal)
            .Skip(Math.Max(0, keep));
    }

    private static bool NeedsRotation(string path, long maxBytes) =>
        maxBytes > 0 && File.Exists(path) && new FileInfo(path).Length >= maxBytes;

    private static string NumberedPath(string path, int index) =>
        path + "." + index.ToString(CultureInfo.InvariantCulture);

    private static LogRotationResult Archive(string archivePath, Func<Exception?> operation)
    {
        try
        {
            var pruneFailure = operation();
            return pruneFailure is null
                ? new(LogRotationState.Rotated, archivePath)
                : new(LogRotationState.Failed, archivePath, pruneFailure);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(LogRotationState.Failed, Failure: ex);
        }
    }
}
