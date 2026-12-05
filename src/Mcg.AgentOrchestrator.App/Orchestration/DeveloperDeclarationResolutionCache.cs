using System.Runtime.InteropServices;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class DeveloperDeclarationResolutionCache
{
    private const int MaxWorktrees = 16;
    private readonly object _gate = new();
    private readonly LinkedList<string> _recency = new();
    private readonly Dictionary<string, (Entry Value, LinkedListNode<string> Node)> _entries = new(StringComparer.Ordinal);
    private readonly Func<string, string, string?, DeveloperDeferredTestSelection> _resolveUncached;
    private readonly Func<string, Action<string>, IEnumerable<string>> _enumerateSourceFiles;

    internal DeveloperDeclarationResolutionCache(
        Func<string, string, string?, DeveloperDeferredTestSelection>? resolveUncached = null,
        Func<string, Action<string>, IEnumerable<string>>? enumerateSourceFiles = null)
    {
        _resolveUncached = resolveUncached ?? DeveloperDeferredTestSelections.Resolve;
        _enumerateSourceFiles = enumerateSourceFiles ?? DeveloperDeferredTestSelections.EnumerateSourceFiles;
    }

    internal DeveloperDeferredTestSelection Resolve(
        string worktreePath, string testsField, string? projectHomeDirectory, string? candidateSha)
    {
        if (string.IsNullOrEmpty(candidateSha))
            return _resolveUncached(worktreePath, testsField, projectHomeDirectory);

        var worktree = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath));
        var inputs = new Inputs(candidateSha, testsField, projectHomeDirectory);
        Inventory? inventory = null;
        DirectoryChanges? changes = null;
        try
        {
            try
            {
                RequireDirectPath(File.GetAttributes(worktree));
                var manifestPath = AcceptanceManifestLocator.Resolve(worktree, projectHomeDirectory);
                var manifest = (Path: manifestPath, Stamp: ReadOptionalFileStamp(manifestPath));
                var previous = FindEntry(worktree);
                if (previous is not null && previous.Inputs == inputs && previous.Inventory.Manifest == manifest &&
                    previous.Inventory.IsCurrent() && ChangesStillCurrent(worktree, previous))
                    return Copy(previous.Selection);

                var root = Path.Combine(worktree, "tests");
                changes = DirectoryChanges.TryOpen(worktree, root);
                if (changes is not null)
                    inventory = CaptureInventory(root, manifest);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Metadata could not establish a cache key. The resolver owns filesystem failure behavior.
            }

            var selection = _resolveUncached(worktreePath, testsField, projectHomeDirectory);
            if (inventory is not null && changes is { IsPending: true })
            {
                StoreEntry(worktree, new Entry(inputs, inventory, Copy(selection), changes));
                changes = null; // The entry now owns the notification handles.
            }
            return selection;
        }
        finally
        {
            changes?.Dispose();
        }
    }

    private Entry? FindEntry(string worktree)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(worktree, out var entry)) return null;
            if (!entry.Value.Changes.IsPending)
            {
                RemoveEntry(entry.Node);
                return null;
            }
            _recency.Remove(entry.Node);
            _recency.AddFirst(entry.Node);
            return entry.Value;
        }
    }

    private bool ChangesStillCurrent(string worktree, Entry previous)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(worktree, out var entry) &&
                ReferenceEquals(entry.Value, previous) && previous.Changes.IsCurrent(worktree);
        }
    }

    private void StoreEntry(string worktree, Entry entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(worktree, out var previous)) RemoveEntry(previous.Node);
            _entries[worktree] = (entry, _recency.AddFirst(worktree));
            if (_entries.Count <= MaxWorktrees) return;
            RemoveEntry(_recency.Last!);
        }
    }

    private void RemoveEntry(LinkedListNode<string> node)
    {
        _entries.Remove(node.Value, out var entry);
        _recency.Remove(node);
        entry.Value.Changes.Dispose();
    }

    private Inventory CaptureInventory(string root, (string Path, FileStamp? Stamp) manifest)
    {
        var directories = new Dictionary<string, DirectoryStamp?>(StringComparer.Ordinal);
        var files = new List<(string Path, FileStamp Stamp)>();

        // Stamp each directory before listing its entries, and every source before resolving.
        // A change during capture or resolution will then invalidate the recorded metadata.
        void RecordDirectory(string path)
        {
            if (!directories.ContainsKey(path)) directories.Add(path, ReadDirectoryStamp(path));
        }

        RecordDirectory(root);
        if (directories[root] is not null)
        {
            foreach (var project in DeveloperDeferredTestSelections.EnumerateTestProjects(root, RecordDirectory))
            {
                foreach (var source in _enumerateSourceFiles(project, RecordDirectory))
                    files.Add((source, ReadFileStamp(source)));
            }
        }

        return new Inventory(manifest, directories, files);
    }

    private static DirectoryStamp? ReadDirectoryStamp(string path)
    {
        var directory = new DirectoryInfo(path);
        var attributes = directory.Attributes;
        if (attributes == (FileAttributes)(-1) || (attributes & FileAttributes.Directory) == 0) return null;
        RequireDirectPath(attributes);
        return new DirectoryStamp(attributes, directory.LastWriteTimeUtc);
    }

    private static FileStamp ReadFileStamp(string path)
    {
        var file = new FileInfo(path);
        var length = file.Length;
        RequireDirectPath(file.Attributes);
        return new FileStamp(length, file.LastWriteTimeUtc);
    }

    private static FileStamp? ReadOptionalFileStamp(string path)
    {
        try { return ReadFileStamp(path); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static void RequireDirectPath(FileAttributes attributes)
    {
        // A link's metadata may stay unchanged when the resolver follows it to edited content.
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Cannot validate declaration resolution through a reparse point.");
    }

    private static DeveloperDeferredTestSelection Copy(DeveloperDeferredTestSelection selection) =>
        new(selection.Selections.ToArray(), selection.NotRun.ToArray());

    private sealed record Inputs(string CandidateSha, string TestsField, string? ProjectHomeDirectory);
    private sealed record Entry(Inputs Inputs, Inventory Inventory, DeveloperDeferredTestSelection Selection,
        DirectoryChanges Changes);
    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc);
    private readonly record struct DirectoryStamp(FileAttributes Attributes, DateTime LastWriteUtc);

    private sealed record Inventory(
        (string Path, FileStamp? Stamp) Manifest,
        Dictionary<string, DirectoryStamp?> Directories,
        List<(string Path, FileStamp Stamp)> Files)
    {
        internal bool IsCurrent() =>
            Directories.All(directory => ReadDirectoryStamp(directory.Key) == directory.Value) &&
            Files.All(file => ReadOptionalFileStamp(file.Path) == file.Stamp);
    }

    private sealed class DirectoryChanges(
        PanelProducerWindowsIdentity identity, ChangeNotification worktree, ChangeNotification? tests) : IDisposable
    {
        private const uint FileName = 0x1;
        private const uint DirectoryName = 0x2;
        private const uint Attributes = 0x4;

        internal static DirectoryChanges? TryOpen(string worktree, string root)
        {
            if (!OperatingSystem.IsWindows() || !ChangeNotification.IsLocalFixedDrive(worktree) ||
                ReadIdentity(worktree) is not { } identity)
                return null;

            // A subtree registration follows the opened directory. Watch its parent for
            // replacement of tests/ and verify that the worktree path still names the same directory.
            var worktreeChanges = ChangeNotification.Open(worktree, subtree: false, DirectoryName | Attributes);
            var testsChanges = Directory.Exists(root)
                ? ChangeNotification.Open(root, subtree: true, FileName | DirectoryName | Attributes)
                : null;
            var changes = new DirectoryChanges(identity, worktreeChanges, testsChanges);
            if (changes.IsPending) return changes;
            changes.Dispose();
            return null;
        }

        internal bool IsPending => worktree.IsPending && tests?.IsPending != false;

        internal bool IsCurrent(string path) => ReadIdentity(path) == identity && IsPending;

        private static PanelProducerWindowsIdentity? ReadIdentity(string path)
        {
            using var handle = PanelProducerDirectoryListing.OpenWindowsDirectory(path);
            return handle.IsInvalid
                ? null
                : PanelProducerWindowsIdentity.ReadExtended(handle) ?? PanelProducerWindowsIdentity.ReadLegacy(handle);
        }

        public void Dispose()
        {
            tests?.Dispose();
            worktree.Dispose();
        }
    }

    private sealed class ChangeNotification : SafeHandleMinusOneIsInvalid
    {
        private const uint WaitTimeout = 258;
        private const uint DriveFixed = 3;

        private ChangeNotification() : base(ownsHandle: true) { }

        internal static bool IsLocalFixedDrive(string path) =>
            GetDriveTypeW(Path.GetPathRoot(path)!) == DriveFixed;

        internal static ChangeNotification Open(string path, bool subtree, uint filter)
        {
            if (path.Length >= 248 && !path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                !path.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
            }
            return FindFirstChangeNotificationW(path, subtree, filter);
        }

        // Poll the kernel registration directly. A FileSystemWatcher callback can lag a
        // completed rename or create and would leave a window for returning stale results.
        internal bool IsPending => !IsInvalid && WaitForSingleObject(this, 0) == WaitTimeout;

        protected override bool ReleaseHandle() => FindCloseChangeNotification(handle);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern ChangeNotification FindFirstChangeNotificationW(
            string path, [MarshalAs(UnmanagedType.Bool)] bool subtree, uint filter);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string rootPath);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint WaitForSingleObject(ChangeNotification notification, uint milliseconds);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindCloseChangeNotification(nint notification);
    }
}
