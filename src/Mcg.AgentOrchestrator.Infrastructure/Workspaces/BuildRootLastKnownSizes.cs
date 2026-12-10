namespace Mcg.AgentOrchestrator.Infrastructure;

// The last complete measurement of each observed goal root, independent of watcher invalidation.
internal sealed class BuildRootLastKnownSizes
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly object _gate = new();
    private readonly Dictionary<string, TerminalBuildRootRetainedBytes.Measurement> _sizes = new(PathComparer);

    internal bool TryGet(string root, out TerminalBuildRootRetainedBytes.Measurement size)
    {
        lock (_gate) return _sizes.TryGetValue(Normalize(root), out size);
    }

    internal void Record(string root, TerminalBuildRootRetainedBytes.Measurement size)
    {
        if (!size.Complete) return;
        lock (_gate) _sizes[Normalize(root)] = size;
    }

    internal void Forget(string root)
    {
        lock (_gate) _sizes.Remove(Normalize(root));
    }

    internal void RetainOnly(string goalsFolder, IReadOnlyCollection<string> presentRoots)
    {
        var folder = Normalize(goalsFolder);
        var present = presentRoots.Select(Normalize).ToHashSet(PathComparer);
        lock (_gate)
        {
            var absent = _sizes.Keys.Where(root => PathComparer.Equals(Path.GetDirectoryName(root), folder) &&
                !present.Contains(root)).ToArray();
            foreach (var root in absent)
                _sizes.Remove(root);
        }
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
