using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreTesterDiffTestClasses
{
    internal static IReadOnlyList<FindingEvidenceSelection> Read(string worktree, string baseCommit,
        string candidate, DeferredTestSourceFacts facts, AcceptanceGateEngineSettings? settings = null)
    {
        // Treat renames as a deletion and an addition. Only candidate-side files can contribute.
        var diff = GitCli.RunForRepository(worktree, "diff", "--no-ext-diff", "--no-renames",
            "--diff-filter=AMT", "--name-only", "-z", baseCommit, candidate, "--", "tests/");
        if (!diff.Succeeded || diff.DrainTimedOut)
            throw new IOException($"Cannot read candidate test paths: {diff.Error.Trim()}");
        if (diff.Output.Length == 0) return [];
        var paths = diff.Output.Split('\0');
        if (paths[^1].Length != 0 || paths.Take(paths.Length - 1).Any(string.IsNullOrEmpty))
            throw new InvalidDataException("Malformed candidate test path list.");

        var changedSources = paths[..^1].Where(IsTestSource).ToArray();
        if (changedSources.Length == 0) return [];

        var tree = GitCli.RunForRepository(worktree, "ls-tree", "-r", "--full-tree", "-z", candidate, "--", "tests/");
        if (!tree.Succeeded || tree.DrainTimedOut)
            throw new IOException($"Cannot read candidate test tree: {tree.Error.Trim()}");
        var candidateFiles = tree.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(entry => entry.StartsWith("100644 blob ", StringComparison.Ordinal) ||
                entry.StartsWith("100755 blob ", StringComparison.Ordinal))
            .Select(entry => entry[(entry.IndexOf('\t') + 1)..]).ToArray();
        var selection = Select(worktree, changedSources, candidateFiles, facts, settings);
        // The candidate tree bounds membership. Verify the checkout used to read those sources.
        var status = GitCli.RunForRepository(worktree, "status", "--porcelain=v2", "--branch",
            "--untracked-files=all", "--", "tests/");
        const string headPrefix = "# branch.oid ";
        var lines = status.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (!status.Succeeded || status.DrainTimedOut ||
            !lines.Any(line => line.StartsWith(headPrefix, StringComparison.Ordinal) &&
                line[headPrefix.Length..].StartsWith(candidate, StringComparison.OrdinalIgnoreCase)) ||
            lines.Any(line => !line.StartsWith("# ", StringComparison.Ordinal)))
            throw new IOException("Candidate test sources could not be verified against the worktree.");
        return selection;
    }

    internal static IReadOnlyList<FindingEvidenceSelection> Select(string worktree,
        IReadOnlyList<string> paths, IReadOnlyList<string> candidateFiles, DeferredTestSourceFacts sourceFacts,
        AcceptanceGateEngineSettings? settings = null)
    {
        var projectFiles = candidateFiles.Where(path => IsProjectSourcePath(path) &&
            path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
        var configured = DeclaredTestProjectInventory.DeclaredProjects(settings, settings?.DeclaredDotnetTestChecks)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var projects = projectFiles.GroupBy(ParentPath, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group
                .OrderByDescending(configured.Contains).ThenBy(path => path, StringComparer.Ordinal).First(),
                StringComparer.Ordinal);
        var owners = candidateFiles.Where(IsTestSource)
            .Select(path => (Path: path, Project: FindProject(path, projects)))
            .Where(source => source.Project is not null)
            .ToDictionary(source => source.Path, source => source.Project!, StringComparer.Ordinal);
        var sourcesByProject = owners.ToLookup(source => source.Value, source => source.Key, StringComparer.Ordinal);
        var facts = sourceFacts.ForWorktree(worktree);
        var probe = new DeferredTestClassTestMethodProbe(facts);
        var selections = new List<FindingEvidenceSelection>();
        foreach (var path in paths)
        {
            if (!owners.TryGetValue(path, out var project)) continue;
            var source = ReadableSourcePath(worktree, path);
            var directory = ParentPath(project);
            var selector = configured.Contains(project) || ParentPath(directory) != "tests"
                ? project : Path.GetFileName(directory);
            selections.AddRange(probe.TestClassesDeclaredIn(project, source,
                    () => sourcesByProject[project].Select(file => ReadableSourcePath(worktree, file)))
                .Select(name => new FindingEvidenceSelection(selector, name)));
        }
        return selections.Distinct().OrderBy(ConductorDriver.FormatFindingEvidenceSelection, StringComparer.Ordinal).ToArray();
    }

    private static bool IsTestSource(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && IsProjectSourcePath(path);

    private static bool IsProjectSourcePath(string path) =>
        path.StartsWith("tests/", StringComparison.Ordinal) &&
        path.Count(character => character == '/') >= 2 &&
        !path.Split('/').Any(segment => segment is "bin" or "obj");

    private static string ParentPath(string path) => path[..path.LastIndexOf('/')];

    private static string? FindProject(string path, IReadOnlyDictionary<string, string> projects)
    {
        for (var directory = ParentPath(path); directory != "tests"; directory = ParentPath(directory))
        {
            if (projects.TryGetValue(directory, out var project)) return project;
        }
        return null;
    }

    private static string ReadableSourcePath(string worktree, string relativePath)
    {
        var path = worktree;
        foreach (var segment in relativePath.Split('/'))
        {
            path = Path.Combine(path, segment);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Candidate test source crosses a linked path: {relativePath}");
        }
        return path;
    }
}
