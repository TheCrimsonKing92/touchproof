using System.IO.Enumeration;
using System.Runtime.ExceptionServices;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal readonly record struct DirectorySizeEntry(
    string? Path, FileAttributes Attributes, long Length, DateTime CreationTimeUtc, DateTime LastWriteTimeUtc)
{
    internal bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
    internal bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;
}

internal readonly record struct DirectorySizeWalk(
    long Bytes, long Files, bool Observed, long Unreadable, long ReparsePoints, ExceptionDispatchInfo? FirstFailure)
{
    internal bool Complete => Unreadable == 0;
}

internal sealed class DirectorySizeWalker(
    Action<string>? traversalStarted = null, Action<string>? directoryEnumerated = null)
{
    internal static DirectorySizeWalker Default { get; } = new();

    private static readonly EnumerationOptions ListingOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false
    };

    internal DirectorySizeWalk Measure(string root, bool discardPartialListing = false, bool stopOnFailure = false) =>
        Walk(root, directoryOnly: false, stopOnFailure: stopOnFailure, discardPartialListing: discardPartialListing);

    // A filter observes each entry, including skipped links. Its result controls file accounting only.
    internal DirectorySizeWalk MeasureDirectory(string root, Func<DirectorySizeEntry, bool>? includeEntry = null,
        bool stopOnFailure = false) => Walk(root, directoryOnly: true, includeEntry, stopOnFailure);

    private DirectorySizeWalk Walk(string root, bool directoryOnly, Func<DirectorySizeEntry, bool>? includeEntry = null,
        bool stopOnFailure = false, bool discardPartialListing = false)
    {
        traversalStarted?.Invoke(root);
        try
        {
            var attributes = File.GetAttributes(root);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return new(0, 0, true, 0, 1, null);
            if ((attributes & FileAttributes.Directory) == 0)
            {
                if (directoryOnly) throw new DirectoryNotFoundException();
                return new(new FileInfo(root).Length, 1, true, 0, 0, null);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(0, 0, false, 1, 0, ExceptionDispatchInfo.Capture(error));
        }

        long bytes = 0, files = 0, unreadable = 0, reparsePoints = 0;
        var observed = false;
        ExceptionDispatchInfo? firstFailure = null;
        FileSystemEnumerable<DirectorySizeEntry>.FindTransform transform = includeEntry is null
            ? static (ref FileSystemEntry entry) => ReadEntry(ref entry, includeDetails: false)
            : static (ref FileSystemEntry entry) => ReadEntry(ref entry, includeDetails: true);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            var queuedBeforeListing = pending.Count;
            long listingBytes = 0, listingFiles = 0;
            try
            {
                directoryEnumerated?.Invoke(directory);
                foreach (var entry in new FileSystemEnumerable<DirectorySizeEntry>(directory, transform, ListingOptions))
                {
                    var include = includeEntry?.Invoke(entry) ?? true;
                    if (entry.IsReparsePoint) reparsePoints++;
                    else if (entry.IsDirectory) pending.Push(entry.Path!);
                    else if (include)
                    {
                        listingBytes = checked(listingBytes + entry.Length);
                        listingFiles++;
                    }
                }
                observed = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                unreadable++;
                firstFailure ??= ExceptionDispatchInfo.Capture(error);
                if (discardPartialListing)
                {
                    // Storage health accounts only for listings that finished successfully.
                    while (pending.Count > queuedBeforeListing) pending.Pop();
                    listingBytes = 0;
                    listingFiles = 0;
                }
            }

            bytes = checked(bytes + listingBytes);
            files += listingFiles;
            observed |= listingFiles != 0;
            if (stopOnFailure && firstFailure is not null) break;
        }

        return new(bytes, files, observed, unreadable, reparsePoints, firstFailure);
    }

    private static DirectorySizeEntry ReadEntry(ref FileSystemEntry entry, bool includeDetails)
    {
        var attributes = entry.Attributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return new(includeDetails ? entry.ToFullPath() : null, attributes, 0, default, default);

        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        return new(includeDetails || isDirectory ? entry.ToFullPath() : null, attributes,
            isDirectory ? 0 : entry.Length,
            includeDetails ? entry.CreationTimeUtc.UtcDateTime : default,
            includeDetails ? entry.LastWriteTimeUtc.UtcDateTime : default);
    }
}
