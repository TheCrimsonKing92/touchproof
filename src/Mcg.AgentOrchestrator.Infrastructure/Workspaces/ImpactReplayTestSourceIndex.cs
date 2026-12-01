using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure;

// One checkout owns these trees; path mapping and guard discovery share them.
internal sealed class ImpactReplayTestSourceIndex
{
    internal IReadOnlyList<SyntaxTree> Trees { get; }
    internal IReadOnlyList<ImpactReplayChangedSourceRouting.Project>? Projects { get; }
    internal string? RepositoryRoot { get; }
    internal ImpactReplayTestSourceIndex(IEnumerable<string> files,
        IReadOnlyList<ImpactReplayChangedSourceRouting.Project>? projects = null, string? repositoryRoot = null,
        ParsedSources? parsedSources = null)
        : this(files.Distinct(StringComparer.Ordinal).Select(file =>
        {
            var tree = parsedSources?.FindCurrentTree(file) ?? CSharpSourceFileRootReader.Read(file).SyntaxTree;
            return tree.FilePath.Equals(file, StringComparison.Ordinal) ? tree : tree.WithFilePath(file);
        }), projects, repositoryRoot)
    {
    }

    // The same parser inventory can be supplied in memory without filesystem or assembly discovery.
    internal ImpactReplayTestSourceIndex(IEnumerable<SyntaxTree> trees,
        IReadOnlyList<ImpactReplayChangedSourceRouting.Project>? projects = null, string? repositoryRoot = null)
    {
        Trees = trees.ToArray();
        Projects = projects;
        RepositoryRoot = repositoryRoot;
        foreach (var tree in Trees)
            if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                throw new InvalidDataException($"Cannot parse test source '{tree.FilePath}'.");
    }

    // Pass cold inventory parses directly to the guard index for this invocation. Existing
    // extract and parsed-root caches still own their own hits and lifetimes.
    internal sealed class ParsedSources
    {
        private readonly ConcurrentDictionary<string, ParsedSource> _sources = new(StringComparer.Ordinal);

        internal SyntaxNode Parse(string path, string text, long length, DateTime lastWriteUtc)
        {
            var tree = AcceptanceTestClassSourceScanner.ParseText(text, path);
            _sources[path] = new(tree, length, lastWriteUtc);
            return tree.GetRoot();
        }

        internal SyntaxTree? FindCurrentTree(string path)
        {
            if (!_sources.TryGetValue(path, out var source)) return null;
            var file = new FileInfo(path);
            return file.Exists && file.Length == source.Length && file.LastWriteTimeUtc == source.LastWriteUtc
                ? source.Tree : null;
        }

        private sealed record ParsedSource(SyntaxTree Tree, long Length, DateTime LastWriteUtc);
    }

    internal static string ClassName(ClassDeclarationSyntax declaration)
    {
        var space = string.Join(".", declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Reverse().Select(node => node.Name.ToString()));
        var name = string.Join("+", declaration.AncestorsAndSelf().OfType<ClassDeclarationSyntax>()
            .Reverse().Select(node => node.Identifier.ValueText));
        return space.Length == 0 ? name : space + "." + name;
    }
}
