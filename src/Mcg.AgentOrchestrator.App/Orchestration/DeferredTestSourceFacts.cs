using System.Runtime.InteropServices;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Win32.SafeHandles;
using AncestryFile = Mcg.AgentOrchestrator.Infrastructure.AcceptanceTestClassSourceScannerFactAncestry.AncestryFile;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class DeferredTestSourceFacts(
    Func<string, string?, IEnumerable<string>>? enumerate = null,
    Func<string, string>? readText = null,
    Func<string, CompilationUnitSyntax>? readRoot = null)
{
    private const int MaxWorktrees = 16;
    private static readonly StringComparer WorktreeComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly LinkedList<(string Path, Worktree Facts)> _worktrees = new();

    internal Worktree ForWorktree(string path)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        lock (_worktrees)
        {
            for (var entry = _worktrees.First; entry is not null; entry = entry.Next)
            {
                if (!WorktreeComparer.Equals(fullPath, entry.Value.Path)) continue;
                _worktrees.Remove(entry);
                _worktrees.AddFirst(entry);
                entry.Value.Facts.RefreshListings(fullPath);
                return entry.Value.Facts;
            }

            var facts = new Worktree(enumerate ?? EnumerateDirectory, readText ?? File.ReadAllText,
                readRoot ?? (path => CSharpSourceFileRootReader.Read(path)));
            facts.RefreshListings(fullPath);
            _worktrees.AddFirst((fullPath, facts));
            if (_worktrees.Count > MaxWorktrees)
            {
                _worktrees.Last!.Value.Facts.Dispose();
                _worktrees.RemoveLast();
            }
            return facts;
        }
    }

    private static IEnumerable<string> EnumerateDirectory(string path, string? pattern) =>
        pattern is null ? Directory.EnumerateDirectories(path) : Directory.EnumerateFiles(path, pattern);

    internal sealed class Worktree(Func<string, string?, IEnumerable<string>> enumerate, Func<string, string> readText,
        Func<string, CompilationUnitSyntax> readRoot) : IDisposable
    {
        private readonly object _sync = new();
        private readonly Dictionary<(string Path, string? Pattern), string[]> _directories = new();
        private readonly Dictionary<string, (FileStamp Stamp, string Value)> _text = new();
        private readonly Dictionary<string, (FileStamp Stamp, string[]? Value)> _candidates = new();
        private readonly Dictionary<string, (FileStamp Stamp, AncestryFile? Value)> _ancestry = new();
        private DirectoryNotification? _notification;
        private PanelProducerWindowsIdentity? _watchedIdentity;

        internal void RefreshListings(string worktree)
        {
            lock (_sync)
            {
                var identity = DirectoryNotification.ReadIdentity(worktree);
                if (identity is not null && identity == _watchedIdentity && _notification is { IsPending: true }) return;

                DropListings();
                if (identity is null) return;
                _notification = DirectoryNotification.Open(worktree);
                _watchedIdentity = identity;
            }
        }

        public void Dispose()
        {
            lock (_sync) DropListings();
        }

        private void DropListings()
        {
            _notification?.Dispose();
            _notification = null;
            _watchedIdentity = null;
            _directories.Clear();
        }

        internal IEnumerable<string> EnumerateDirectories(string path) => GetEntries(path, null);
        internal IEnumerable<string> EnumerateSources(string path) => GetEntries(path, "*.cs");
        internal bool HasProjectFile(string path) => GetEntries(path, "*.csproj", firstOnly: true).Length != 0;

        internal string ReadText(string path) => ReadFile(path, _text, readText);

        internal string[]? ReadCandidateNames(string path, Func<CompilationUnitSyntax, string[]> select,
            bool requireReadableSource = false) =>
            ReadParsed(path, _candidates, select, requireReadableSource);

        internal AncestryFile? ReadAncestry(string path, bool requireReadableSource) =>
            ReadParsed(path, _ancestry, AcceptanceTestClassSourceScannerFactAncestry.Extract, requireReadableSource);

        private string[] GetEntries(string path, string? pattern, bool firstOnly = false)
        {
            string[] ReadEntries()
            {
                var entries = enumerate(path, pattern);
                return (firstOnly ? entries.Take(1) : entries).ToArray();
            }

            lock (_sync)
            {
                var directory = new DirectoryInfo(path);
                if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    _notification is not { IsPending: true })
                    return ReadEntries();

                var key = (path, pattern);
                if (_directories.TryGetValue(key, out var cached)) return cached;
                var entries = ReadEntries();
                _directories[key] = entries;
                return entries;
            }
        }

        private T? ReadParsed<T>(string path, Dictionary<string, (FileStamp Stamp, T? Value)> entries,
            Func<CompilationUnitSyntax, T> select, bool requireReadableSource) where T : class
        {
            try
            {
                return ReadFile(path, entries, Read);
            }
            catch (Exception exception) when (!requireReadableSource && (exception is IOException or UnauthorizedAccessException))
            {
                return null;
            }

            T? Read(string sourcePath)
            {
                var root = readRoot(sourcePath);
                return root.ContainsDiagnostics ? null : select(root);
            }
        }

        private T ReadFile<T>(string path, Dictionary<string, (FileStamp Stamp, T Value)> entries,
            Func<string, T> read)
        {
            lock (_sync)
            {
                var file = new FileInfo(path);
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    entries.Remove(path);
                    return read(path);
                }

                var stamp = new FileStamp(file.Length, file.LastWriteTimeUtc);
                if (entries.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Value;
                var value = read(path);
                entries[path] = (stamp, value);
                return value;
            }
        }

        private readonly record struct FileStamp(long Length, DateTime LastWriteTimeUtc);
    }

    private sealed class DirectoryNotification : SafeHandleMinusOneIsInvalid
    {
        private const uint MembershipChanges = 0x1 | 0x2 | 0x4; // File names, directory names and attributes.
        private const uint WaitTimeout = 258;
        private const uint DriveFixed = 3;

        private DirectoryNotification() : base(ownsHandle: true) { }

        internal static PanelProducerWindowsIdentity? ReadIdentity(string worktree)
        {
            if (!OperatingSystem.IsWindows() || GetDriveTypeW(Path.GetPathRoot(worktree)!) != DriveFixed) return null;

            try
            {
                if (IsReparsePoint(worktree) || IsReparsePoint(Path.Combine(worktree, "tests"))) return null;
                using var handle = PanelProducerDirectoryListing.OpenWindowsDirectory(worktree);
                return handle.IsInvalid ? null :
                    PanelProducerWindowsIdentity.ReadExtended(handle) ?? PanelProducerWindowsIdentity.ReadLegacy(handle);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static bool IsReparsePoint(string path) =>
            (new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) != 0;

        internal static DirectoryNotification Open(string path)
        {
            if (path.Length >= 248 && !path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                !path.StartsWith(@"\\.\", StringComparison.Ordinal))
                path = @"\\?\" + path;
            // Include the worktree root so replacement of tests/ also signals the registration.
            return FindFirstChangeNotificationW(path, subtree: true, MembershipChanges);
        }

        // Poll the kernel registration before using a listing. A directory's write time
        // can be restored after a change, and managed watcher callbacks can lag the edit.
        internal bool IsPending => !IsInvalid && WaitForSingleObject(this, 0) == WaitTimeout;

        protected override bool ReleaseHandle() => FindCloseChangeNotification(handle);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern DirectoryNotification FindFirstChangeNotificationW(
            string path, [MarshalAs(UnmanagedType.Bool)] bool subtree, uint filter);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string rootPath);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint WaitForSingleObject(DirectoryNotification notification, uint milliseconds);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindCloseChangeNotification(nint notification);
    }
}
