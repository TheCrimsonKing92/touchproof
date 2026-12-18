using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// The candidate walk can reuse declaration discovery across changed files. The worktree
// can reuse individual source facts across deferred selections.
internal sealed class DeferredTestClassTestMethodProbe(DeferredTestSourceFacts.Worktree? facts = null)
{
    private readonly Dictionary<string, (string[] Files, DemandTestClassAncestryResolver Resolver)> _worktreeProjects =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, DemandTestClassAncestryResolver> _candidateProjects = new(StringComparer.Ordinal);

    internal bool DeclaresTestMethod(string projectDirectory, string className)
    {
        if (!_worktreeProjects.TryGetValue(projectDirectory, out var project))
        {
            var files = DeveloperDeferredTestSelections.EnumerateSourceFiles(projectDirectory, null, facts).ToArray();
            var resolver = facts is null
                ? new DemandTestClassAncestryResolver(files, ReadText, Read)
                : new DemandTestClassAncestryResolver(files, ReadText, path => facts.ReadAncestry(path, requireReadableSource: false));
            project = (files, resolver);
            _worktreeProjects.Add(projectDirectory, project);
        }

        var startFiles = project.Files.Where(path => Path.GetFileName(path)
            .Equals(className + ".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        // A partial declaration needs discovery because another file may own its test method.
        var ownDeclarations = startFiles.SelectMany(path => facts is null
            ? CandidateIdentities(Read(path))
            : facts.ReadCandidateNames(path, CandidateIdentities) ?? []);
        if (!ownDeclarations.Any(name => ClassName(name) == className)) return false;

        return project.Resolver.Resolve(startFiles, className).Any(name => ClassName(name) == className);
    }

    internal IReadOnlyList<string> TestClassesDeclaredIn(string project, string sourcePath,
        IEnumerable<string> projectSources, Func<string, string> readSource)
    {
        var source = Parse(sourcePath);
        var declarations = CandidateIdentities(source.ContainsDiagnostics ? null : source);
        if (declarations.Length == 0) return [];
        if (!_candidateProjects.TryGetValue(project, out var resolver))
        {
            resolver = new DemandTestClassAncestryResolver(projectSources.ToArray(), readSource, Parse);
            _candidateProjects.Add(project, resolver);
        }
        var classes = resolver.Resolve(sourcePath, source);
        return declarations.Where(classes.Contains).Select(ClassName)
            .Distinct(StringComparer.Ordinal).ToArray();

        CompilationUnitSyntax Parse(string path) => CSharpSyntaxTree.ParseText(readSource(path)).GetCompilationUnitRoot();
    }

    private static string ClassName(string identity) => identity.Split(['.', '+'])[^1];

    private static string[] CandidateIdentities(CompilationUnitSyntax? root) =>
        CandidateDeclarations(root).Select(AcceptanceTestClassSourceScanner.NameOf).ToArray();

    private static IEnumerable<ClassDeclarationSyntax> CandidateDeclarations(CompilationUnitSyntax? root) =>
        root is null ? [] : root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(type =>
            type.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.PartialKeyword)) ||
            type.Members.OfType<MethodDeclarationSyntax>().Any(method => method.AttributeLists.Count > 0));

    private string? ReadText(string path)
    {
        try
        {
            return facts is null ? File.ReadAllText(path) : facts.ReadText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static CompilationUnitSyntax? Read(string path)
    {
        try
        {
            var root = CSharpSourceFileRootReader.Read(path);
            return root.ContainsDiagnostics ? null : root;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
