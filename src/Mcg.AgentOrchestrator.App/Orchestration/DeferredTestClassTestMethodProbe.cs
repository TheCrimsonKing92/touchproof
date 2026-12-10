using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Project-wide results belong to one resolution. The worktree can reuse individual source facts.
// The ancestry resolver checks directly declared methods and resolves source identities,
// including aliases and partial declarations; it does not count inherited test methods.
internal sealed class DeferredTestClassTestMethodProbe(DeferredTestSourceFacts.Worktree? facts = null)
{
    private readonly Dictionary<string, HashSet<string>> _testClasses = new(StringComparer.OrdinalIgnoreCase);

    internal bool DeclaresTestMethod(string projectDirectory, string className)
    {
        if (!_testClasses.TryGetValue(projectDirectory, out var classes))
        {
            var files = DeveloperDeferredTestSelections.EnumerateSourceFiles(projectDirectory, null, facts).ToArray();
            // Reject the common helper case without parsing the whole project. A partial
            // declaration needs the index because another file may own its test method.
            var ownDeclarations = files.Where(path => Path.GetFileName(path)
                    .Equals(className + ".cs", StringComparison.OrdinalIgnoreCase))
                .SelectMany(path => facts is null
                    ? CandidateIdentities(Read(path, requireReadableSource: false))
                    : facts.ReadCandidateNames(path, CandidateIdentities) ?? []).ToArray();
            if (!ownDeclarations.Any(name => ClassName(name) == className))
                return false;
            // The cold AlphaHelper fixture trace was dominated by the whole-project probe:
            // 33 probe source reads and 33 ancestry extractions, versus one source read for the name lookup.
            classes = ResolveProject(files, requireReadableSources: false);
            _testClasses.Add(projectDirectory, classes);
        }
        return classes.Any(name => ClassName(name) == className);
    }

    internal IReadOnlyList<string> TestClassesDeclaredIn(string project, string sourcePath,
        IEnumerable<string> projectSources, Func<string, string> readSource)
    {
        var source = Parse(sourcePath);
        var declarations = CandidateIdentities(source.ContainsDiagnostics ? null : source);
        if (declarations.Length == 0) return [];
        if (!_testClasses.TryGetValue(project, out var classes))
        {
            classes = AcceptanceTestClassSourceScannerFactAncestry.Resolve(projectSources
                .Select(path => path == sourcePath ? source : Parse(path))
                .Where(root => !root.ContainsDiagnostics)
                .Select(AcceptanceTestClassSourceScannerFactAncestry.Extract));
            _testClasses.Add(project, classes);
        }
        return declarations.Where(classes.Contains).Select(ClassName)
            .Distinct(StringComparer.Ordinal).ToArray();

        CompilationUnitSyntax Parse(string path) => CSharpSyntaxTree.ParseText(readSource(path)).GetCompilationUnitRoot();
    }

    private HashSet<string> ResolveProject(IEnumerable<string> files, bool requireReadableSources) =>
        AcceptanceTestClassSourceScannerFactAncestry.Resolve(facts is null
            ? files.Select(path => Read(path, requireReadableSources)).OfType<CompilationUnitSyntax>()
                .Select(AcceptanceTestClassSourceScannerFactAncestry.Extract)
            : files.Select(path => facts.ReadAncestry(path, requireReadableSources)));

    private static string ClassName(string identity) => identity.Split(['.', '+'])[^1];

    private static string[] CandidateIdentities(CompilationUnitSyntax? root) =>
        CandidateDeclarations(root).Select(AcceptanceTestClassSourceScanner.NameOf).ToArray();

    private static IEnumerable<ClassDeclarationSyntax> CandidateDeclarations(CompilationUnitSyntax? root) =>
        root is null ? [] : root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(type =>
            type.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.PartialKeyword)) ||
            type.Members.OfType<MethodDeclarationSyntax>().Any(method => method.AttributeLists.Count > 0));

    private static CompilationUnitSyntax? Read(string path, bool requireReadableSource)
    {
        try
        {
            var root = CSharpSourceFileRootReader.Read(path);
            return root.ContainsDiagnostics ? null : root;
        }
        catch (Exception exception) when (!requireReadableSource && (exception is IOException or UnauthorizedAccessException))
        {
            return null;
        }
    }
}
