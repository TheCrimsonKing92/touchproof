using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.Infrastructure;

/// <summary>Process-lifetime metadata and declared names, published atomically per full search root.</summary>
internal static class AcceptanceTestSourceIndexStore
{
    private static readonly ConcurrentDictionary<string, RootEntry> Roots = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static FrozenDictionary<string, ImmutableArray<string>>? GetIndex(
        string searchRoot, Func<string, long, DateTime, SourceFile?, SourceFile?> readSource)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(searchRoot));
            var entry = Roots.GetOrAdd(root, static _ => new RootEntry());
            lock (entry.Sync)
            {
                var previous = entry.Snapshot;
                var mirror = FindMirror(root);
                // Exact spelling matters for file paths, including a case-only rename on Windows.
                var files = new Dictionary<string, SourceFile>(StringComparer.Ordinal);
                var changed = previous is null;
                foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.cs", SearchOption.AllDirectories))
                {
                    var path = file.FullName;
                    if (!AcceptanceTestSourceResolver.IsWithinDirectory(path, root) ||
                        AcceptanceTestSourceResolver.HasGeneratedPathSegment(path)) continue;

                    var size = file.Length;
                    var lastWrite = file.LastWriteTimeUtc;
                    if (previous is not null && previous.Files.TryGetValue(path, out var cached) &&
                        cached.Size == size && cached.LastWriteTimeUtc == lastWrite)
                    {
                        files.Add(path, cached);
                        continue;
                    }

                    changed = true;
                    // A published mirror can skip first-time Roslyn parsing in this worktree.
                    // Pass only the corresponding file. The request checks its actual bytes.
                    SourceFile? mirroredFile = null;
                    if (mirror is { } indexedMirror)
                    {
                        var mirrorPath = Path.Combine(indexedMirror.Root, Path.GetRelativePath(root, path));
                        indexedMirror.Snapshot.Files.TryGetValue(mirrorPath, out mirroredFile);
                    }
                    // Later requests retry unreadable sources.
                    var source = readSource(path, size, lastWrite, mirroredFile);
                    if (source is not null) files.Add(path, source);
                }

                if (!changed && files.Count == previous!.Files.Count) return previous.Index;

                var matches = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (var (path, file) in files)
                foreach (var name in file.Names)
                {
                    if (!matches.TryGetValue(name, out var paths)) matches[name] = paths = [];
                    paths.Add(path);
                }

                // Keep full paths here: each Request owns repository-relative conversion and sorting.
                var index = matches.ToFrozenDictionary(pair => pair.Key,
                    pair => pair.Value.ToImmutableArray(), StringComparer.Ordinal);
                entry.Snapshot = new Snapshot(files.ToFrozenDictionary(StringComparer.Ordinal), index);
                return index;
            }
        }
        catch (Exception ex) when (AcceptanceTestSourceResolver.IsResolutionFailure(ex))
        {
            // Never publish a partial refresh or return an older success for this failed lookup.
            return null;
        }
    }

    private static (string Root, Snapshot Snapshot)? FindMirror(string root)
    {
        for (var checkout = new DirectoryInfo(root);
             checkout.Parent is { Parent: { } repository } worktrees;
             checkout = worktrees)
        {
            if (!Roots.Comparer.Equals(worktrees.Name, GoalWorktreeLayout.DirectoryName) ||
                !File.Exists(Path.Combine(checkout.FullName, ".git"))) continue;

            var mirrorRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                Path.Combine(repository.FullName, Path.GetRelativePath(checkout.FullName, root))));
            // Read the atomically published snapshot without acquiring a second root lock.
            return Roots.TryGetValue(mirrorRoot, out var entry) && entry.Snapshot is { } snapshot
                ? (mirrorRoot, snapshot)
                : null;
        }
        return null;
    }

    private sealed class RootEntry
    {
        internal object Sync { get; } = new();
        internal volatile Snapshot? Snapshot;
    }

    internal sealed record SourceFile(long Size, DateTime LastWriteTimeUtc, string ContentHash, ImmutableArray<string> Names);
    private sealed record Snapshot(FrozenDictionary<string, SourceFile> Files,
        FrozenDictionary<string, ImmutableArray<string>> Index);
}
