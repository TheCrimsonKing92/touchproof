using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record DeveloperDeferredTestSelection(
    IReadOnlyList<FindingEvidenceSelection> Selections,
    IReadOnlyList<string> NotRun);

internal static class DeveloperDeferredTestSelections
{
    internal static Func<string, string, string?, DeveloperDeferredTestSelection> CreateReusableResolver()
    {
        var sourceFacts = new DeferredTestSourceFacts();
        return (worktree, tests, home) => Resolve(worktree, tests, home, sourceFacts);
    }

    internal static DeveloperDeferredTestSelection Resolve(
        string worktreePath, string testsField, string? projectHomeDirectory = null) =>
        Resolve(worktreePath, testsField, projectHomeDirectory, null);

    internal static DeveloperDeferredTestSelection Resolve(
        string worktreePath, string testsField, string? projectHomeDirectory, DeferredTestSourceFacts? sourceFacts)
    {
        var declared = DeclaredTestEvidenceSelectors.ForProject(worktreePath, testsField, projectHomeDirectory);
        if (declared is not null) return declared;
        var facts = sourceFacts?.ForWorktree(worktreePath);
        var resolved = ResolveNamesCore(worktreePath, DeveloperDeferredTestClassNames.Parse(testsField), false, facts);
        var probe = new DeferredTestClassTestMethodProbe(facts);
        var selections = new List<FindingEvidenceSelection>();
        var notRun = resolved.NotRun.ToList();
        foreach (var selection in resolved.Selections)
        {
            // Preserve existing resolution for conventional test names, including source-only stubs.
            if (selection.TestClass.EndsWith("Tests", StringComparison.Ordinal) ||
                probe.DeclaresTestMethod(Path.Combine(worktreePath, "tests", selection.TestProject), selection.TestClass))
                selections.Add(selection);
            else
                notRun.Add(selection.TestClass);
        }
        return new(selections, notRun);
    }

    internal static DeveloperDeferredTestSelection ResolveNames(
        string worktreePath, IReadOnlyList<string> distinctNames, bool requireUniqueSourceFile = false) =>
        ResolveNamesCore(worktreePath, distinctNames, requireUniqueSourceFile, null);

    internal static DeveloperDeferredTestSelection ResolveNames(string worktreePath,
        IReadOnlyList<string> distinctNames, bool requireUniqueSourceFile, DeferredTestSourceFacts sourceFacts) =>
        ResolveNamesCore(worktreePath, distinctNames, requireUniqueSourceFile, sourceFacts.ForWorktree(worktreePath));

    private static DeveloperDeferredTestSelection ResolveNamesCore(string worktreePath,
        IReadOnlyList<string> distinctNames, bool requireUniqueSourceFile, DeferredTestSourceFacts.Worktree? facts)
    {
        var root = Path.Combine(worktreePath, "tests");
        if (!Directory.Exists(root)) return new DeveloperDeferredTestSelection([], distinctNames);

        var projects = EnumerateTestProjects(root, null, facts).ToArray();
        var sourceFiles = projects.ToDictionary(
            project => project,
            project => EnumerateSourceFiles(project, null, facts).ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        var selections = new List<FindingEvidenceSelection>();
        var notRun = new List<string>();
        foreach (var name in distinctNames)
        {
            var declaringProjects = projects.SelectMany(project =>
                    sourceFiles[project][name + ".cs"]
                        .Where(path => DeclaresClass(path, name, facts))
                        .Select(_ => project))
                .ToArray();
            var matches = declaringProjects.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (matches.Length != 1 || requireUniqueSourceFile && declaringProjects.Length != 1)
            {
                notRun.Add(name);
                continue;
            }
            selections.Add(new FindingEvidenceSelection(Path.GetFileName(matches[0]), name));
        }
        return new DeveloperDeferredTestSelection(selections, notRun);
    }

    internal static IEnumerable<string> EnumerateTestProjects(string root, Action<string>? visitDirectory = null,
        DeferredTestSourceFacts.Worktree? facts = null)
    {
        foreach (var directory in facts?.EnumerateDirectories(root) ?? Directory.EnumerateDirectories(root))
        {
            visitDirectory?.Invoke(directory);
            if (facts?.HasProjectFile(directory) ??
                Directory.EnumerateFiles(directory, "*.csproj", SearchOption.TopDirectoryOnly).Any())
                yield return directory;
        }
    }

    internal static IEnumerable<string> EnumerateSourceFiles(string root) => EnumerateSourceFiles(root, null);

    internal static IEnumerable<string> EnumerateSourceFiles(string root, Action<string>? visitDirectory) =>
        EnumerateSourceFiles(root, visitDirectory, null);

    internal static IEnumerable<string> EnumerateSourceFiles(string root, Action<string>? visitDirectory,
        DeferredTestSourceFacts.Worktree? facts)
    {
        // A linked project can have descendants outside the worktree notification's scope.
        if (facts is not null && (new DirectoryInfo(root).Attributes & FileAttributes.ReparsePoint) != 0)
            facts = null;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            visitDirectory?.Invoke(directory);
            foreach (var path in facts?.EnumerateSources(directory) ??
                     Directory.EnumerateFiles(directory, "*.cs", SearchOption.TopDirectoryOnly))
                yield return path;
            foreach (var child in facts?.EnumerateDirectories(directory) ??
                     Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(child);
                if (name is "bin" or "obj" ||
                    (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                pending.Push(child);
            }
        }
    }

    private static bool DeclaresClass(string path, string name, DeferredTestSourceFacts.Worktree? facts)
    {
        try
        {
            return Regex.IsMatch(facts is null ? File.ReadAllText(path) : facts.ReadText(path),
                @"\b(?:class|record|struct)\s+" + Regex.Escape(name) + @"\b",
                RegexOptions.CultureInvariant);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
