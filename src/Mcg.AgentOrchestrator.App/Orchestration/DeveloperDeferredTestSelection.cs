using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record DeveloperDeferredTestSelection(
    IReadOnlyList<FindingEvidenceSelection> Selections,
    IReadOnlyList<string> NotRun);

internal static class DeveloperDeferredTestSelections
{
    internal static DeveloperDeferredTestSelection Resolve(
        string worktreePath, string testsField, string? projectHomeDirectory = null)
    {
        var declared = DeclaredTestEvidenceSelectors.ForProject(worktreePath, testsField, projectHomeDirectory);
        if (declared is not null) return declared;
        var resolved = ResolveNames(worktreePath, DeveloperDeferredTestClassNames.Parse(testsField));
        var probe = new DeferredTestClassTestMethodProbe();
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
        string worktreePath, IReadOnlyList<string> distinctNames, bool requireUniqueSourceFile = false)
    {
        var root = Path.Combine(worktreePath, "tests");
        if (!Directory.Exists(root)) return new DeveloperDeferredTestSelection([], distinctNames);

        var projects = EnumerateTestProjects(root).ToArray();
        var sourceFiles = projects.ToDictionary(
            project => project,
            project => EnumerateSourceFiles(project).ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        var selections = new List<FindingEvidenceSelection>();
        var notRun = new List<string>();
        foreach (var name in distinctNames)
        {
            var declaringProjects = projects.SelectMany(project =>
                    sourceFiles[project][name + ".cs"]
                        .Where(path => DeclaresClass(path, name))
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

    internal static IEnumerable<string> EnumerateTestProjects(string root, Action<string>? visitDirectory = null)
    {
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            visitDirectory?.Invoke(directory);
            if (Directory.EnumerateFiles(directory, "*.csproj", SearchOption.TopDirectoryOnly).Any())
                yield return directory;
        }
    }

    internal static IEnumerable<string> EnumerateSourceFiles(string root) => EnumerateSourceFiles(root, null);

    internal static IEnumerable<string> EnumerateSourceFiles(string root, Action<string>? visitDirectory)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            visitDirectory?.Invoke(directory);
            foreach (var path in Directory.EnumerateFiles(directory, "*.cs", SearchOption.TopDirectoryOnly))
                yield return path;
            foreach (var child in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(child);
                if (name is "bin" or "obj" ||
                    (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                pending.Push(child);
            }
        }
    }

    private static bool DeclaresClass(string path, string name)
    {
        try
        {
            return Regex.IsMatch(File.ReadAllText(path),
                @"\b(?:class|record|struct)\s+" + Regex.Escape(name) + @"\b",
                RegexOptions.CultureInvariant);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
