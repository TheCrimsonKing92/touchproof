using System.IO.Enumeration;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Source discovery is deliberately conservative: unresolved test/trait attributes, inheritance,
// conditional source or syntax errors cannot authorize removing a requested class.
internal sealed class FocusedEvidenceTraitExclusionDiscovery
{
    private readonly IReadOnlyList<Declaration> _declarations;
    private readonly IReadOnlyList<FocusedEvidenceUsingDirectiveFact> _globalUsings;
    private readonly Lazy<HashSet<string>> _checkoutTypeNames;

    private FocusedEvidenceTraitExclusionDiscovery(IReadOnlyList<Declaration> declarations,
        IReadOnlyList<FocusedEvidenceUsingDirectiveFact> globalUsings, string worktreePath)
    {
        _declarations = declarations;
        _globalUsings = globalUsings;
        _checkoutTypeNames = new(() => ReadCheckoutTypeNames(worktreePath));
    }

    private sealed record Declaration(FocusedEvidenceDeclarationFacts.DeclaredType Type,
        FocusedEvidenceDeclarationFacts File, string Path);

    internal static FocusedEvidenceTraitExclusionDiscovery? Read(string worktreePath, string project)
    {
        try
        {
            var store = FocusedEvidenceDeclarationFactStore.Current;
            var files = FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(worktreePath, project)
                .Select(path => (Path: path, Facts: store.Read(path, worktreePath))).ToArray();
            // Unrelated conditional files need not defeat the proof; inspect selected declarations below.
            if (files.Any(file => file.Facts.ContainsDiagnostics)) return null;
            return new(files.SelectMany(file => file.Facts.Types.Select(type => new Declaration(type, file.Facts, file.Path))).ToArray(),
                files.SelectMany(file => file.Facts.Usings).Where(item => item.IsGlobal).ToArray(), worktreePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal bool HasMatchingDeclaration(string selector) => MatchingDeclarations(selector).Any();

    private IEnumerable<Declaration> MatchingDeclarations(string selector) =>
        _declarations.Where(declaration => declaration.Type.QualifiedName.Contains(selector, StringComparison.OrdinalIgnoreCase));

    internal IReadOnlyList<string>? ProveExcluded(string selector, IReadOnlyList<FocusedEvidenceFilterToken> tokens,
        IReadOnlyList<(string Key, string Value)> exclusions) =>
        ProveTraits(selector, tokens, exclusions, allowTestFreeBaseChain: false);

    internal bool ProveTraitOnEveryTest(string selector, string key, string value)
    {
        try
        {
            return ProveTraits(selector, [], [(key, value)], allowTestFreeBaseChain: true) is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The lazy checkout scan can fail after project discovery succeeded.
            return false;
        }
    }

    private IReadOnlyList<string>? ProveTraits(string selector, IReadOnlyList<FocusedEvidenceFilterToken> tokens,
        IReadOnlyList<(string Key, string Value)> exclusions, bool allowTestFreeBaseChain)
    {
        var matched = MatchingDeclarations(selector).GroupBy(declaration => declaration.Type.QualifiedName).ToArray();
        if (matched.Length == 0) return null;
        if (allowTestFreeBaseChain && (matched.Length != 1 ||
            !matched[0].Key.Equals(selector, StringComparison.OrdinalIgnoreCase) &&
            !matched[0].Key.EndsWith("." + selector, StringComparison.OrdinalIgnoreCase))) return null;
        var reasons = new SortedSet<string>(StringComparer.Ordinal);
        var discovered = 0;
        foreach (var type in matched)
        {
            var className = type.Key;
            if (tokens.Any(token => token.Kind == FocusedEvidenceTokenKind.ExcludedClass &&
                className.Contains(token.Value, StringComparison.OrdinalIgnoreCase))) continue;
            if (type.Any(part => part.Type.Shape.HasTypeParameters ||
                part.Type.Shape.IsAbstract || part.Type.Shape.IsStructOrInterface || part.Type.Shape.IsNested ||
                part.File.ContainsDirectives)) return null;
            var classTraits = new List<(string Key, string Value)>();
            foreach (var part in type)
                if (!ReadAttributes(part.Type.Shape.Attributes, part.File, classTraits, out _)) return null;
            foreach (var (file, method) in type.SelectMany(part => part.Type.Shape.Methods.Select(method => (part.File, method))))
            {
                var traits = new List<(string Key, string Value)>(classTraits);
                if (!ReadAttributes(method.Attributes, file, traits, out var isTest)) return null;
                if (!isTest) continue;
                discovered++;
                var removing = exclusions.Where(exclusion => traits.Any(trait =>
                    trait.Key.Equals(exclusion.Key, StringComparison.Ordinal) &&
                    trait.Value.Equals(exclusion.Value, StringComparison.Ordinal))).ToArray();
                if (removing.Length == 0) return null;
                foreach (var exclusion in removing)
                    reasons.Add($"excluded-by-trait:{exclusion.Key}={exclusion.Value}");
            }
            if (allowTestFreeBaseChain)
            {
                if (!HasTestFreeBaseChain(type, new(StringComparer.Ordinal))) return null;
            }
            else if (type.Any(part => part.Type.HasBaseList && !HasOnlyTestFreeInterfaces(part))) return null;
        }
        return discovered > 0 ? reasons.ToArray() : null;
    }

    private bool HasTestFreeBaseChain(IGrouping<string, Declaration> type, HashSet<string> visited)
    {
        if (!visited.Add(type.Key)) return false;
        foreach (var part in type.Where(part => part.Type.HasBaseList))
        {
            if (HasUsingAlias(part.File) || part.Type.Shape.BaseTypeNames.IsEmpty) return false;
            foreach (var name in part.Type.Shape.BaseTypeNames)
            {
                if (name == "object") continue;
                if (name is "System.Object" or "global::System.Object")
                {
                    if (_declarations.Any(candidate => candidate.Type.QualifiedName == "System.Object")) return false;
                    continue;
                }
                if (TestFreeInterfaceName(SyntaxFactory.ParseTypeName(name)) is { } known &&
                    !_checkoutTypeNames.Value.Contains(known)) continue;

                var qualified = name.StartsWith("global::", StringComparison.Ordinal) ? name[8..] : name;
                var candidates = _declarations.Where(candidate => candidate.Type.QualifiedName == qualified ||
                    (name == qualified && candidate.Type.QualifiedName.EndsWith("." + name, StringComparison.Ordinal)))
                    .GroupBy(candidate => candidate.Type.QualifiedName).ToArray();
                if (candidates.Length != 1) return false;
                var ancestor = candidates[0];
                var namespaceEnd = type.Key.LastIndexOf('.');
                var currentNamespace = namespaceEnd < 0 ? "" : type.Key[..namespaceEnd];
                if (ancestor.Key != qualified && ancestor.Key != currentNamespace + "." + name &&
                    !part.File.Usings.Concat(_globalUsings).Any(import => ancestor.Key == import.Name + "." + name))
                    return false;
                foreach (var declaration in ancestor)
                {
                    var shape = declaration.Type.Shape;
                    if (!declaration.Type.IsClassOrNonStructRecord || shape.HasTypeParameters || shape.IsNested ||
                        declaration.File.ContainsDirectives || !ReadAttributes(shape.Attributes, declaration.File, [], out _))
                        return false;
                    foreach (var method in shape.Methods)
                        if (!ReadAttributes(method.Attributes, declaration.File, [], out var isTest) || isTest)
                            return false;
                }
                if (!HasTestFreeBaseChain(ancestor, visited)) return false;
            }
        }
        visited.Remove(type.Key);
        return true;
    }

    private bool HasOnlyTestFreeInterfaces(Declaration part)
    {
        if (HasUsingAlias(part.File)) return false;
        try
        {
            // Use the original base syntax so a base-constructor invocation cannot appear to be an interface.
            var baseLists = CSharpSourceFileRootReader.Read(part.Path).DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Where(type => type.BaseList is not null &&
                    FocusedEvidenceParsedRootCache.GetDeclaredTypeName(type).QualifiedName == part.Type.QualifiedName)
                .Select(type => type.BaseList!).ToArray();
            return baseLists.Length > 0 && baseLists.All(list => list.Types.Count > 0 && list.Types.All(entry =>
                entry is SimpleBaseTypeSyntax { ContainsDiagnostics: false } simple &&
                TestFreeInterfaceName(simple.Type) is { } name && !_checkoutTypeNames.Value.Contains(name)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? TestFreeInterfaceName(TypeSyntax type)
    {
        var qualifier = type switch
        {
            SimpleNameSyntax => null,
            QualifiedNameSyntax { Left: IdentifierNameSyntax identifier } => identifier.Identifier.ValueText,
            QualifiedNameSyntax
            {
                Left: AliasQualifiedNameSyntax { Alias.Identifier.Text: "global", Name: IdentifierNameSyntax identifier }
            } => identifier.Identifier.ValueText,
            _ => string.Empty
        };
        var name = type is QualifiedNameSyntax qualified ? qualified.Right : type as SimpleNameSyntax;
        return (qualifier, name?.Identifier.ValueText, name) switch
        {
            (null or "System", "IDisposable" or "IAsyncDisposable", IdentifierNameSyntax systemInterface) =>
                systemInterface.Identifier.ValueText,
            (null or "Xunit", "IAsyncLifetime", IdentifierNameSyntax lifetimeInterface) => lifetimeInterface.Identifier.ValueText,
            (null or "Xunit", "IClassFixture", GenericNameSyntax { Arity: 1 } fixtureInterface)
                when fixtureInterface.TypeArgumentList.Arguments[0] is not OmittedTypeArgumentSyntax => fixtureInterface.Identifier.ValueText,
            _ => null
        };
    }

    private static HashSet<string> ReadCheckoutTypeNames(string worktreePath)
    {
        var paths = new FileSystemEnumerable<string>(worktreePath, (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
            })
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                !entry.IsDirectory && entry.FileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase),
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                !entry.FileName.Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                !entry.FileName.Equals("obj", StringComparison.OrdinalIgnoreCase) &&
                !entry.FileName.Equals(".git", StringComparison.OrdinalIgnoreCase)
        };
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var root = CSharpSourceFileRootReader.Read(path);
            AddDeclaredTypeNames(root, names);
            if (root.ContainsDirectives)
                AddConditionalTypeNames(root, names);
        }
        return names;
    }

    private static void AddDeclaredTypeNames(CompilationUnitSyntax root, HashSet<string> names)
    {
        foreach (var declaration in root.DescendantNodes(node =>
            node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax))
        {
            if (declaration is BaseTypeDeclarationSyntax type)
                names.Add(type.Identifier.ValueText);
            else if (declaration is DelegateDeclarationSyntax @delegate)
                names.Add(@delegate.Identifier.ValueText);
        }
    }

    private static void AddConditionalTypeNames(CompilationUnitSyntax root, HashSet<string> names)
    {
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        AddConditionalSymbols(root, symbols);
        if (symbols.Count == 0) return;

        // Parse whole configurations so declarations can span directive boundaries.
        var source = root.SyntaxTree.GetText();
        var options = (CSharpParseOptions)root.SyntaxTree.Options;
        var enabled = new List<string>();
        string[] knownSymbols;
        do
        {
            knownSymbols = symbols.ToArray();
            VisitConfigurations(0);
        }
        while (symbols.Count != knownSymbols.Length);

        void VisitConfigurations(int index)
        {
            if (index < knownSymbols.Length)
            {
                VisitConfigurations(index + 1);
                enabled.Add(knownSymbols[index]);
                VisitConfigurations(index + 1);
                enabled.RemoveAt(enabled.Count - 1);
                return;
            }

            if (enabled.Count == 0) return; // The default parse was already inspected.
            var alternate = CSharpSyntaxTree.ParseText(source, options.WithPreprocessorSymbols(enabled))
                .GetCompilationUnitRoot();
            AddDeclaredTypeNames(alternate, names);
            // A different configuration can expose directives previously inside multiline trivia or strings.
            AddConditionalSymbols(alternate, symbols);
        }
    }

    private static void AddConditionalSymbols(CompilationUnitSyntax root, HashSet<string> symbols)
    {
        foreach (var trivia in root.DescendantTrivia())
        {
            if (trivia.GetStructure() is not ConditionalDirectiveTriviaSyntax directive) continue;
            foreach (var identifier in directive.Condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                symbols.Add(identifier.Identifier.ValueText);
        }
    }

    private bool ReadAttributes(IEnumerable<FocusedEvidenceAttributeUsageFact> attributes,
        FocusedEvidenceDeclarationFacts file, List<(string Key, string Value)> traits, out bool isTest)
    {
        isTest = false;
        foreach (var attribute in attributes)
        {
            if (IsXunit(attribute.Name, "Trait", file))
            {
                if (attribute is not { HasTwoStringLiteralArguments: true, FirstArgument: { } key, SecondArgument: { } value })
                    return false;
                traits.Add((key, value));
            }
            else if (IsTestAttribute(attribute.Name, file, new HashSet<string>(StringComparer.Ordinal)))
                isTest = true;
            else if (!new[] { "InlineData", "MemberData", "ClassData", "Collection" }
                .Any(name => IsXunit(attribute.Name, name, file)))
                return false;
        }
        return true;
    }

    private bool IsTestAttribute(string name, FocusedEvidenceDeclarationFacts file, HashSet<string> seen)
    {
        if (HasUsingAlias(file)) return false;
        if (IsXunit(name, "Fact", file) || IsXunit(name, "Theory", file)) return true;
        var normalized = NormalizeAttributeName(name);
        if (!seen.Add(normalized)) return false;
        var candidates = _declarations.Where(declaration => NormalizeAttributeName(declaration.Type.QualifiedName) == normalized ||
            NormalizeAttributeName(declaration.Type.SimpleName) == normalized).ToArray();
        return candidates.Length == 1 && candidates[0].Type.Shape.BaseTypeNames is { Length: 1 } bases &&
            !candidates[0].File.ContainsDirectives && IsTestAttribute(bases[0], candidates[0].File, seen);
    }

    private bool IsXunit(string name, string expected, FocusedEvidenceDeclarationFacts file)
    {
        if (HasUsingAlias(file)) return false;
        var normalized = NormalizeAttributeName(name.Replace("global::", string.Empty, StringComparison.Ordinal));
        if (_declarations.Any(declaration => NormalizeAttributeName(declaration.Type.QualifiedName) == "Xunit." + expected))
            return false;
        if (normalized == "Xunit." + expected) return true;
        if (normalized != expected) return false;
        // A local lookalike or alias is not proof of an xUnit attribute.
        if (_declarations.Any(declaration => NormalizeAttributeName(declaration.Type.SimpleName) == expected)) return false;
        return file.Usings.Any(item => item.Name == "Xunit") || _globalUsings.Any(item => item.Name == "Xunit");
    }

    private bool HasUsingAlias(FocusedEvidenceDeclarationFacts file) =>
        file.Usings.Any(item => item.HasAlias) || _globalUsings.Any(item => item.HasAlias);

    private static string NormalizeAttributeName(string name) => name.EndsWith("Attribute", StringComparison.Ordinal)
        ? name[..^9] : name;
}
