namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class StorageRetentionAttemptEntryOwnership
{
    private readonly Dictionary<RetentionAttemptIdentity, List<FileSystemInfo>> _entries =
        new(ReferenceEqualityComparer.Instance);

    internal StorageRetentionAttemptEntryOwnership(
        IEnumerable<(RetentionAttemptIdentity Owner, FileSystemInfo Entry)> assignments)
    {
        foreach (var (owner, entry) in assignments)
        {
            if (!_entries.TryGetValue(owner, out var entries))
                _entries.Add(owner, entries = []);
            entries.Add(entry);
        }
    }

    internal IReadOnlyList<FileSystemInfo> EntriesFor(RetentionAttemptIdentity attempt) =>
        _entries.TryGetValue(attempt, out var entries) ? entries : [];

    internal static StorageRetentionAttemptEntryOwnership Build(string goalDirectory,
        IEnumerable<FileSystemInfo> entries, IReadOnlyCollection<RetentionAttemptIdentity> attempts)
    {
        var declared = new Dictionary<string, RetentionAttemptIdentity?>(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var byId = new Dictionary<string, RetentionAttemptIdentity>(StringComparer.OrdinalIgnoreCase);
        foreach (var attempt in attempts)
        {
            byId.TryAdd(attempt.AttemptId, attempt);
            foreach (var path in attempt.DeclaredPaths ?? [])
            {
                var relative = Path.GetRelativePath(goalDirectory, path);
                if (relative == "." || !StorageRetentionMaintenance.IsContainedRelativePath(relative)) continue;
                var separator = relative.AsSpan().IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var entryName = separator < 0 ? relative : relative[..separator];
                if (declared.TryGetValue(entryName, out var previous))
                {
                    if (!ReferenceEquals(previous, attempt)) declared[entryName] = null;
                }
                else
                {
                    declared.Add(entryName, attempt);
                }
            }
        }

        return new StorageRetentionAttemptEntryOwnership(AssignEntries());

        IEnumerable<(RetentionAttemptIdentity, FileSystemInfo)> AssignEntries()
        {
            var names = byId.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var entry in entries)
            {
                if (!declared.TryGetValue(entry.Name, out var owner))
                    owner = FindNamedOwner(entry.Name, names);
                if (owner is not null) yield return (owner, entry);
            }
        }
    }

    private static RetentionAttemptIdentity? FindNamedOwner(ReadOnlySpan<char> name,
        Dictionary<string, RetentionAttemptIdentity>.AlternateLookup<ReadOnlySpan<char>> names)
    {
        if (names.TryGetValue(name, out var owner)) return owner;
        for (var index = name.Length - 1; index >= 0; index--)
        {
            if (name[index] is ('.' or '-') && names.TryGetValue(name[..index], out owner))
                return owner;
        }
        return null;
    }
}
