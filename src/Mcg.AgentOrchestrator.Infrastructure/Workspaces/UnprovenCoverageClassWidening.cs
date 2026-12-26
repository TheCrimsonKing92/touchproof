using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Core.CSharpTestClassScanner;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class UnprovenCoverageClassWidening
{
    internal static ReverseDependencyTestSelection WidenLiveSelection(
        IReadOnlyList<AcceptanceTestClassDescriptor> classes, ImpactReplayTestSourceIndex sources,
        IReadOnlyList<string> changedSources, ReverseDependencyTestSelection selection, SelectionSourceTexts? sourceTexts)
        => WidenLiveSelectionWithEvidence(classes, sources, changedSources, selection, sourceTexts).Selection;

    internal static (ReverseDependencyTestSelection Selection, UnprovenCoverageWideningEvidence Evidence)
        WidenLiveSelectionWithEvidence(
            IReadOnlyList<AcceptanceTestClassDescriptor> classes, ImpactReplayTestSourceIndex sources,
            IReadOnlyList<string> changedSources, ReverseDependencyTestSelection selection, SelectionSourceTexts? sourceTexts)
    {
        if (changedSources.Count == 0) return (selection, UnprovenCoverageWideningEvidence.Empty);
        try
        {
            var root = sources.RepositoryRoot!;
            var projects = sources.Projects!;
            var boundary = UnexpandedShippingTypes(root, projects, changedSources, sourceTexts);
            if (boundary.Count == 0) return (selection, UnprovenCoverageWideningEvidence.Empty);

            var scanned = classes.ToLookup(item => item.FullName.Split('.', '+').Last(), StringComparer.Ordinal);
            var owners = projects.SelectMany(project => project.Sources.Select(file => (file, project.Path)))
                .ToLookup(item => item.file, item => item.Path, StringComparer.OrdinalIgnoreCase);
            var additions = new SortedDictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var tree in sources.Trees)
            {
                var text = tree.GetText().ToString();
                if (!boundary.Any(name => text.Contains(name, StringComparison.Ordinal))) continue;
                var symbols = ReadCoverageSymbols(text, tree.FilePath);
                foreach (var type in symbols.DeclaredTypes)
                {
                    // A partial declaration can carry the reference while another part owns the facts.
                    if (!type.ReferencedIdentifiers.Overlaps(boundary) || !scanned.Contains(type.Name)) continue;
                    foreach (var project in owners[tree.FilePath])
                    {
                        var key = Path.GetRelativePath(root, project).Replace('\\', '/');
                        if (!scanned[type.Name].Any(item => item.TestProjectPath is null ||
                            Path.GetFullPath(item.TestProjectPath, root).Equals(project, StringComparison.OrdinalIgnoreCase))) continue;
                        if (!additions.TryGetValue(key, out var names))
                        {
                            names = new SortedSet<string>(StringComparer.Ordinal);
                            additions.Add(key, names);
                        }
                        names.Add(type.Name);
                    }
                }
            }
            // Snapshot before UnionWith folds base classes into the project sets.
            var added = additions.Values.SelectMany(names => names)
                .Except(selection.TestClassNames, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var evidence = new UnprovenCoverageWideningEvidence(boundary.Order(StringComparer.Ordinal).ToArray(), added);
            if (additions.Count == 0) return (selection, evidence);

            var grouped = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (project, names) in additions)
            {
                names.UnionWith(selection.TestClassesByProject?.GetValueOrDefault(project) ?? []);
                grouped.Add(project, names.ToArray());
            }
            if (selection.TestClassesByProject is { } existing)
                foreach (var entry in existing) grouped.TryAdd(entry.Key, entry.Value);

            return (selection with
            {
                TestClassNames = selection.TestClassNames.Concat(additions.Values.SelectMany(names => names))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                TestClassesByProject = grouped.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase)
            }, evidence);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return (ReverseDependencyTestSelection.Unreadable(error.Message, selection.CacheReceipt, selection.Headroom),
                UnprovenCoverageWideningEvidence.Empty);
        }
    }

    private static HashSet<string> UnexpandedShippingTypes(string root,
        IReadOnlyList<ImpactReplayChangedSourceRouting.Project> projects, IReadOnlyList<string> changedSources,
        SelectionSourceTexts? sourceTexts)
    {
        var paths = StringComparer.OrdinalIgnoreCase;
        var changed = changedSources.Select(path => Path.GetFullPath(path, root)).ToHashSet(paths);
        var files = projects.SelectMany(project => project.References ?? throw new InvalidDataException(project.Path))
            .Except(projects.Select(project => project.Path), paths)
            .SelectMany(project => FileSystemTestClassDeclarationReader.EnumerateProjectSourceFiles(Path.GetDirectoryName(project)!))
            .Distinct(paths);
        var pending = new Dictionary<string, string>(paths);
        var seeds = new List<HashSet<string>>();
        var declarations = new List<SourceTypeDeclaration>();
        foreach (var file in files)
        {
            var text = sourceTexts?.Read(file) ?? File.ReadAllText(file);
            if (!changed.Contains(file))
            {
                pending.Add(file, text);
                continue;
            }
            var types = ReadCoverageSymbols(text, file).DeclaredTypes;
            declarations.AddRange(types);
            seeds.Add(types.Select(type => type.Name).ToHashSet(StringComparer.Ordinal));
        }

        const int WidenedHop = 2;
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var seed in seeds)
        {
            var seen = new HashSet<string>(seed, StringComparer.Ordinal);
            var frontier = seed;
            for (var hop = 1; hop <= WidenedHop && frontier.Count > 0; hop++)
            {
                // Parse a file once, when it first mentions a reachable name. Retain all
                // declarations for later frontiers and independent changed-file walks.
                foreach (var (file, text) in pending)
                {
                    if (!frontier.Any(name => text.Contains(name, StringComparison.Ordinal))) continue;
                    declarations.AddRange(ReadCoverageSymbols(text, file).DeclaredTypes);
                    pending.Remove(file);
                }
                frontier = declarations.Where(type => type.ReferencedIdentifiers.Overlaps(frontier))
                    .Select(type => type.Name).Where(seen.Add).ToHashSet(StringComparer.Ordinal);
                // Core visits tests through hop one. Cover only hop two and stop before expanding it.
                if (hop == WidenedHop) result.UnionWith(frontier);
            }
        }
        return result;
    }

    private static SourceSymbols ReadCoverageSymbols(string text, string path) =>
        TryReadSourceSymbols(text, out var symbols) ? symbols :
            throw new InvalidDataException($"Cannot parse source '{path}'.");
}
