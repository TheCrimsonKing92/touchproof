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
                    ? CandidateNames(Read(path))
                    : facts.ReadCandidateNames(path, CandidateNames) ?? []).ToArray();
            if (!ownDeclarations.Contains(className, StringComparer.Ordinal))
                return false;
            // The cold AlphaHelper fixture trace was dominated by the whole-project probe:
            // 33 probe source reads and 33 ancestry extractions, versus one source read for the name lookup.
            classes = AcceptanceTestClassSourceScannerFactAncestry.Resolve(facts is null
                ? files.Select(Read).OfType<CompilationUnitSyntax>().Select(AcceptanceTestClassSourceScannerFactAncestry.Extract)
                : files.Select(facts.ReadAncestry));
            _testClasses.Add(projectDirectory, classes);
        }
        return classes.Any(name => name.Split(['.', '+'])[^1] == className);
    }

    private static string[] CandidateNames(CompilationUnitSyntax? root) =>
        root is null ? [] : root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(type =>
            type.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.PartialKeyword)) ||
            type.Members.OfType<MethodDeclarationSyntax>().Any(method => method.AttributeLists.Count > 0))
            .Select(type => type.Identifier.ValueText).ToArray();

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
