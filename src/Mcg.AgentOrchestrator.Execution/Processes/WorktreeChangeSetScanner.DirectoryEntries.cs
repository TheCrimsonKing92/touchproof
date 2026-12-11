using System.IO.Enumeration;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static partial class WorktreeChangeSetScanner
{
    private static readonly AsyncLocal<bool> PerPathStateForced = new();
    private static readonly AsyncLocal<FileSystemQueryObserver?> QueryObserver = new();
    private static readonly AsyncLocal<Action?> BeforeRecheck = new();

    internal static IDisposable ForcePerPathState() => SetScanSetting(PerPathStateForced, true);

    internal static IDisposable ObserveFileSystemQueries(Action<string> stateQuery, Action<string> enumeration) =>
        SetScanSetting(QueryObserver, new FileSystemQueryObserver(stateQuery, enumeration));

    internal static IDisposable BeforeConsistencyRecheck(Action action) => SetScanSetting(BeforeRecheck, action);

    private static IDisposable SetScanSetting<T>(AsyncLocal<T> setting, T value)
    {
        var scope = new ScanSettingScope<T>(setting, setting.Value);
        setting.Value = value;
        return scope;
    }

    private sealed class ScanSettingScope<T>(AsyncLocal<T> setting, T previous) : IDisposable
    {
        public void Dispose() => setting.Value = previous;
    }

    private sealed record FileSystemQueryObserver(Action<string> StateQuery, Action<string> Enumeration);

    private static IEnumerable<string> EnumeratePaths(string directory)
    {
        QueryObserver.Value?.Enumeration(directory);
        return Directory.EnumerateFileSystemEntries(directory);
    }

    // Each instance owns one pass. A failed listing is cached as null, so a partial
    // enumeration can never be mistaken for evidence that an entry was missing.
    private sealed class DirectoryEntries(string rootPath)
    {
        private static readonly Listing MissingDirectory = new();
        private readonly string root = Path.TrimEndingDirectorySeparator(rootPath);
        private readonly string rootPrefix = WithDirectorySeparator(rootPath);
        private readonly string gitDirectory = Path.Combine(rootPath, ".git");
        private readonly string gitPrefix = WithDirectorySeparator(Path.Combine(rootPath, ".git"));
        private readonly Dictionary<string, Listing?> listings = new(StringComparer.Ordinal);
        private FileState? rootState;

        internal FileState Read(string path, out bool enumerated)
        {
            enumerated = false;
            if (TryReadEntry(path, out var state))
            {
                // NTFS can defer updating a directory's timestamps in its parent's listing.
                // The directory's own "." entry supplies its state for both passes.
                if (state.Kind == FileKind.Directory)
                {
                    if (GetListing(path)?.DirectoryState is not { } directoryState) return ReadPerPath(path);
                    state = directoryState;
                }
                enumerated = true;
                return state;
            }
            return ReadPerPath(path);
        }

        internal FileKind ReadKind(string path) =>
            TryReadEntry(path, out var state) ? state.Kind : ReadPerPath(path).Kind;

        private bool TryReadEntry(string path, out FileState state)
        {
            state = default;
            return path != rootPath && path != root && Path.GetDirectoryName(path) is { } parent &&
                GetListing(parent) is { } listing && listing.TryRead(Path.GetFileName(path), out state);
        }

        internal FileState ReadPerPath(string path) => path == rootPath || path == root
            ? (rootState ??= ReadState(rootPath))
            : ReadState(path);

        internal IEnumerable<string>? WalkPaths(string directory) =>
            GetListing(directory)?.Names.Select(name => Path.Join(directory, name));

        internal bool NamesChanged(string directory, DirectoryEntries recheck)
        {
            // Compare names even for an empty walked directory. The directory state in
            // its parent's listing may lag a change to the contents on NTFS.
            return listings.TryGetValue(directory == rootPath ? root : directory, out var before) &&
                before is not null && before != MissingDirectory &&
                recheck.GetListing(directory) is { } after && !before.HasSameNames(after);
        }

        private Listing? GetListing(string directory)
        {
            if (directory == rootPath) directory = root;
            if (listings.TryGetValue(directory, out var cached)) return cached;
            // The scanner walks worktree entries and reads specific Git administrative files.
            // Keep administrative directories out of worktree enumeration.
            if (directory != root &&
                (!directory.StartsWith(rootPrefix, StringComparison.Ordinal) ||
                 directory.Length - rootPrefix.Length > MaxWorktreePathLength ||
                 directory.Equals(gitDirectory, StringComparison.OrdinalIgnoreCase) ||
                 directory.StartsWith(gitPrefix, StringComparison.OrdinalIgnoreCase)))
                return null;

            var listing = ReadListing(directory);
            listings.Add(directory, listing);
            return listing;
        }

        private Listing? ReadListing(string directory)
        {
            if (directory == root)
            {
                if (ReadPerPath(root).Kind != FileKind.Directory) return null;
            }
            else
            {
                var parent = GetListing(Path.GetDirectoryName(directory)!);
                if (parent is null || !parent.TryRead(Path.GetFileName(directory), out var state)) return null;
                if (state.Kind == FileKind.Missing) return MissingDirectory;
                if (state.Kind != FileKind.Directory) return null;
            }

            QueryObserver.Value?.Enumeration(directory);
            try
            {
                var entries = new FileSystemEnumerable<DirectoryEntry>(directory, ReadEntry,
                    new EnumerationOptions
                    {
                        AttributesToSkip = 0,
                        IgnoreInaccessible = false,
                        ReturnSpecialDirectories = true,
                    })
                {
                    ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.FileName.SequenceEqual(".."),
                };
                var listing = new Listing();
                foreach (var entry in entries)
                    if (!listing.TryAdd(entry)) return null;
                return listing;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static DirectoryEntry ReadEntry(ref FileSystemEntry entry)
        {
            var name = entry.FileName.ToString();
            var attributes = entry.Attributes;
            if ((attributes & FileAttributes.ReparsePoint) != 0) return new(name, null);
            if ((attributes & (FileAttributes.Device | FileAttributes.Offline)) != 0)
                return new(name, new FileState(FileKind.Unsupported));

            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            return new(name, new FileState(isDirectory ? FileKind.Directory : FileKind.Regular,
                isDirectory ? 0 : entry.Length, Timestamp.FromUtc(entry.CreationTimeUtc.UtcDateTime),
                Timestamp.FromUtc(entry.LastWriteTimeUtc.UtcDateTime)));
        }

        private static string WithDirectorySeparator(string path) =>
            Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;

        private readonly record struct DirectoryEntry(string Name, FileState? State);

        private sealed class Listing
        {
            private readonly Dictionary<string, FileState?> byName = new(StringComparer.Ordinal);
            private HashSet<string>? namesIgnoringCase;

            internal List<string> Names { get; } = [];
            internal FileState? DirectoryState { get; private set; }

            internal bool TryAdd(DirectoryEntry entry)
            {
                if (entry.Name == ".")
                {
                    if (entry.State is { Kind: FileKind.Directory } state) DirectoryState = state;
                    return true;
                }
                if (!byName.TryAdd(entry.Name, entry.State)) return false;
                Names.Add(entry.Name);
                return true;
            }

            internal bool TryRead(string name, out FileState state)
            {
                state = default;
                if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ')) return false;
                if (byName.TryGetValue(name, out var listed))
                {
                    state = listed.GetValueOrDefault();
                    return listed.HasValue;
                }

                // Let the OS handle overlong components, aliases and ambiguous Windows names on a miss.
                return name.Length <= 255 && name.IndexOfAny(['~', ':', '¹', '²', '³']) < 0 &&
                    !GitRevisionReader.IsAmbiguousWindowsRefComponent(name) &&
                    (byName.Count == 0 ||
                     !(namesIgnoringCase ??= new(byName.Keys, StringComparer.OrdinalIgnoreCase)).Contains(name));
            }

            internal bool HasSameNames(Listing other) =>
                byName.Count == other.byName.Count && byName.Keys.All(other.byName.ContainsKey);
        }
    }
}
