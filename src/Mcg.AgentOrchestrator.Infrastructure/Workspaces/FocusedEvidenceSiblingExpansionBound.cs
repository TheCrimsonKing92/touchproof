using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Owns conservative pruning of additional siblings, never the explicitly requested classes.
internal sealed class FocusedEvidenceSiblingExpansionBound
{
    private const int WithinBoundLimit = 16;
    internal static FocusedEvidenceSiblingExpansionBound Shared { get; } = new(32);

    internal FocusedEvidenceSiblingExpansionBound(int memoCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoCapacity);
    }

    internal (IReadOnlyList<string> KeptSiblings, string Reason) Decide(
        string worktreePath,
        string project,
        IReadOnlyList<string> resolvedSiblings,
        IReadOnlyList<string>? changedPaths)
    {
        if (resolvedSiblings.Count <= WithinBoundLimit)
            return (resolvedSiblings, "within-bound");
        if (changedPaths is not { Count: > 0 })
            return (resolvedSiblings, "changed-paths-unavailable");

        var facts = ReadChangedFacts(worktreePath, project, changedPaths);
        return facts is { } readable
            ? ApplyFacts(resolvedSiblings, readable.Names, readable.HasAbstractClass)
            : (resolvedSiblings, "changed-source-unreadable");
    }

    internal (IReadOnlyList<string> KeptSiblings, string Reason) Resolve(
        string worktreePath,
        string project,
        string requestedClass,
        Func<string, IReadOnlyList<string>> changedPathsProvider)
    {
        var siblings = FocusedEvidenceSiblingClassResolver.ResolveSiblingTestClassNames(
            worktreePath, project, requestedClass);
        if (siblings.Count <= WithinBoundLimit)
            return (siblings, "within-bound");

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath));
            IReadOnlyList<string>? changedPaths;
            try { changedPaths = changedPathsProvider(root); }
            catch { changedPaths = null; }
            return Decide(root, project, siblings, changedPaths);
        }
        catch
        {
            return (siblings, "changed-source-unreadable");
        }
    }

    private static (IReadOnlyList<string> KeptSiblings, string Reason) ApplyFacts(
        IReadOnlyList<string> siblings, string[] declaredNames, bool hasAbstractClass)
    {
        if (hasAbstractClass)
            return (siblings, "abstract-layer-changed");

        var names = new HashSet<string>(declaredNames, StringComparer.Ordinal);
        var kept = siblings.Where(names.Contains).ToArray();
        return (kept, $"bounded family={siblings.Count} kept={kept.Length}");
    }

    private static (string[] Names, bool HasAbstractClass)? ReadChangedFacts(
        string worktreePath, string project, IReadOnlyList<string> changedPaths)
    {
        try
        {
            var root = Path.GetFullPath(worktreePath);
            var projectPath = Path.GetFullPath(Path.Combine(root, project.Replace('/', Path.DirectorySeparatorChar)));
            var directory = GetProjectDirectory(root, projectPath);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var hasAbstractClass = false;
            foreach (var changedPath in changedPaths)
            {
                if (!changedPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
                var path = Path.GetFullPath(Path.Combine(root, changedPath.Replace('/', Path.DirectorySeparatorChar)));
                if (!IsWithinDirectory(path, directory) || HasGeneratedPathSegment(path) ||
                    IsOwnedByNestedProject(path, directory)) continue;

                var tree = CSharpSourceFileRootReader.Read(path).SyntaxTree;
                if (tree.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
                    return null;

                foreach (var declaration in tree.GetCompilationUnitRoot().DescendantNodes()
                    .OfType<TypeDeclarationSyntax>()
                    .Where(type => !type.Ancestors().OfType<TypeDeclarationSyntax>().Any()))
                {
                    names.Add(declaration.Identifier.ValueText);
                    hasAbstractClass |= declaration is ClassDeclarationSyntax &&
                        declaration.Modifiers.Any(SyntaxKind.AbstractKeyword);
                }
            }
            // Validate every relevant source before allowing an abstract-layer decision.
            return (names.ToArray(), hasAbstractClass);
        }
        catch
        {
            return null;
        }
    }

    private static string GetProjectDirectory(string root, string projectPath)
    {
        if (!IsWithinDirectory(projectPath, root) || !File.Exists(projectPath))
            throw new IOException("Focused evidence project is unavailable.");
        return Path.GetDirectoryName(projectPath)!;
    }

    private static bool IsOwnedByNestedProject(string path, string projectDirectory)
    {
        for (var current = Path.GetDirectoryName(path);
             current is not null && IsWithinDirectory(current, projectDirectory);
             current = Path.GetDirectoryName(current))
        {
            // A deleted subtree can still belong to a surviving nested project.
            if (Directory.Exists(current) && Directory.EnumerateFiles(current, "*.csproj").Any())
                return true;
        }
        return false;
    }

    private static bool HasGeneratedPathSegment(string path) =>
        path.Split(Path.DirectorySeparatorChar).Any(segment =>
            segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("obj", StringComparison.OrdinalIgnoreCase));

    private static bool IsWithinDirectory(string path, string directory) =>
        path.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
            Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
