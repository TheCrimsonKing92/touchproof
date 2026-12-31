using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class FocusedEvidenceSourceIndex(
    string worktreePath,
    Func<string, string, IEnumerable<string>>? enumerate = null,
    Func<string, string, FocusedEvidenceDeclarationFacts>? readFacts = null,
    Func<string, string>? readText = null,
    Action<string>? onBudgetRead = null,
    Action<string>? onBudgetLookup = null)
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly object _gate = new();
    private readonly Dictionary<string, string[]> _items = new(PathComparer);
    private readonly Dictionary<string, ILookup<string, Candidate>> _names = new(PathComparer);
    private readonly Dictionary<string, FocusedEvidenceDeclarationFacts> _facts = new(PathComparer);
    private readonly Dictionary<string, string> _texts = new(PathComparer);
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _declarations = new(PathComparer);

    private sealed record Candidate(string Path, FocusedEvidenceParsedRootCache.DeclaredTypeName Name);

    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath));

    internal static FocusedEvidenceSourceIndex For(string worktreePath, FocusedEvidenceSourceIndex? index) =>
        index is not null && PathComparer.Equals(index._root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath)))
            ? index : new FocusedEvidenceSourceIndex(worktreePath);

    private string Key(string path) => Path.GetFullPath(path, _root);

    internal IReadOnlyList<string> CompileItems(string project)
    {
        lock (_gate)
        {
            var key = Key(project);
            if (!_items.TryGetValue(key, out var items))
                _items[key] = items = (enumerate ?? FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles)(
                    worktreePath, project).ToArray();
            return items;
        }
    }

    internal FocusedEvidenceDeclarationFacts Facts(string path)
    {
        lock (_gate)
        {
            var key = Key(path);
            if (!_facts.TryGetValue(key, out var facts))
                _facts[key] = facts = readFacts is null
                    ? FocusedEvidenceDeclarationFactStore.Current.ReadSnapshot(path, worktreePath, Text(path))
                    : readFacts(path, worktreePath);
            return facts;
        }
    }

    internal IReadOnlyList<string> FindClassFiles(string project, string className)
    {
        ILookup<string, Candidate> names;
        lock (_gate)
        {
            var key = Key(project);
            if (!_names.TryGetValue(key, out names!))
                _names[key] = names = CompileItems(project)
                    .SelectMany(path => Facts(path).Types.Select(type => new Candidate(path, type.Name)))
                    .ToLookup(candidate => candidate.Name.SimpleName, StringComparer.Ordinal);
        }

        var requested = className.Trim();
        var simple = requested[(requested.LastIndexOf('.') + 1)..];
        return names[simple]
            .Where(candidate => FocusedEvidenceParsedRootCache.FocusedEvidenceTypeMatches(candidate.Name, className))
            .Select(candidate => candidate.Path).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal string Text(string path)
    {
        lock (_gate)
        {
            var key = Key(path);
            if (!_texts.TryGetValue(key, out var text))
                _texts[key] = text = (readText ?? Mcg.AgentOrchestrator.Core.SelectionFileReadProbe.ReadAllText)(path);
            return text;
        }
    }

    internal IReadOnlyDictionary<string, string> BudgetDeclarations(string path, IReadOnlyList<string> terms)
    {
        lock (_gate)
        {
            onBudgetLookup?.Invoke(path);
            var key = Key(path);
            var text = Text(path);
            if (!terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase)))
                return EmptyDeclarations;

            if (!_declarations.TryGetValue(key, out var declarations))
            {
                onBudgetRead?.Invoke(path);
                _declarations[key] = declarations = ParseBudgetDeclarations(path);
            }
            return declarations;
        }
    }

    private static IReadOnlyDictionary<string, string> ParseBudgetDeclarations(string path)
    {
        var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
        var root = CSharpSourceFileRootReader.Read(path);
        foreach (var declaration in root.DescendantNodes().OfType<TypeDeclarationSyntax>()
                     .Where(declaration => declaration is ClassDeclarationSyntax or RecordDeclarationSyntax))
        {
            var namespaceNames = declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
                .Reverse().Select(item => item.Name.ToString());
            var containingTypes = declaration.Ancestors().OfType<TypeDeclarationSyntax>()
                .Reverse().Select(item => item.Identifier.ValueText);
            var simpleName = declaration.Identifier.ValueText;
            declarations[string.Join('.', namespaceNames.Concat(containingTypes).Append(simpleName))] = simpleName;
        }

        return declarations;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyDeclarations = new Dictionary<string, string>();
}
