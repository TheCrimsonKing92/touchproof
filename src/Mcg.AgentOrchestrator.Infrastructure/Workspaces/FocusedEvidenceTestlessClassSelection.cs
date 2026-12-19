using Mcg.AgentOrchestrator.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Only positive source proof can remove a class; an empty execution receipt cannot.
internal static class FocusedEvidenceTestlessClassSelection
{
    internal static List<(string Target, string Project, FocusedEvidenceFilter? Filter)> Apply(
        string worktreePath,
        IReadOnlyList<(string Target, string Project, FocusedEvidenceFilter? Filter)> validated,
        IReadOnlyList<FocusedEvidenceDroppedSelection> priorDrops,
        out IReadOnlyList<FocusedEvidenceDroppedSelection> dropped)
    {
        var result = new List<(string Target, string Project, FocusedEvidenceFilter? Filter)>();
        var omissions = new List<FocusedEvidenceDroppedSelection>(priorDrops);
        var discoveries = new Dictionary<string, Discovery?>(StringComparer.OrdinalIgnoreCase);
        var traitFiltered = validated as FocusedEvidenceTraitExcludedSelection.TraitFilteredSelections;
        foreach (var item in validated)
        {
            if (item.Filter is not { } filter ||
                !filter.Tokens.Any(token => token.Kind == FocusedEvidenceTokenKind.Class) ||
                filter.Tokens.Any(token => token.Kind == FocusedEvidenceTokenKind.Method))
            {
                result.Add(item);
                continue;
            }

            if (!discoveries.TryGetValue(item.Project, out var discovery))
                discoveries[item.Project] = discovery = Read(worktreePath, item.Project);
            var retained = new List<FocusedEvidenceFilterToken>();
            SortedSet<string>? owners = null;
            foreach (var token in filter.Tokens)
            {
                if (token.Kind == FocusedEvidenceTokenKind.Class && discovery is not null && discovery.ProvesTestless(token.Value))
                {
                    var owningClasses = discovery.FindOwners(token.Value);
                    omissions.Add(new(item.Target, item.Project, token.Value, ["declares-no-tests"], owningClasses));
                    if (owningClasses.Length > 0)
                        (owners ??= new(StringComparer.Ordinal)).UnionWith(owningClasses);
                }
                else
                    retained.Add(token);
            }
            if (retained.Count == filter.Tokens.Count)
            {
                result.Add(item);
                continue;
            }
            if (owners is not null)
            {
                var selected = retained.Where(token => token.Kind == FocusedEvidenceTokenKind.Class)
                    .Select(token => token.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var owner in owners)
                {
                    if (!selected.Add(owner)) continue;
                    var reasons = traitFiltered?.ProveExcluded(item.Project, filter, owner);
                    if (reasons is { Count: > 0 })
                    {
                        if (!priorDrops.Any(drop => drop.Target == item.Target && drop.Project == item.Project &&
                            drop.Selection.Equals(owner, StringComparison.OrdinalIgnoreCase) && drop.Reasons.SequenceEqual(reasons)))
                            omissions.Add(new(item.Target, item.Project, owner, reasons));
                    }
                    else
                        retained.Add(new(owner, $"FullyQualifiedName~{owner}", FocusedEvidenceTokenKind.Class, owner, owner));
                }
            }
            if (retained.Any(token => token.Kind == FocusedEvidenceTokenKind.Class))
                result.Add((item.Target, item.Project, filter with { Tokens = retained,
                    CanonicalText = FocusedEvidenceRequestResolver.CanonicalLaunchFilter(retained) }));
        }
        dropped = omissions;
        return result;
    }

    private static Discovery? Read(string worktreePath, string project)
    {
        try
        {
            var store = FocusedEvidenceDeclarationFactStore.Current;
            var projectDirectory = Path.GetDirectoryName(project)!;
            var files = FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(worktreePath, project)
                .Select(path =>
                {
                    var facts = store.Read(path, worktreePath, out var source);
                    var belongsToProject = RepositoryProjectOwnership.FindNestedProjectFile(worktreePath, projectDirectory, path) is null;
                    return (Facts: facts, Snapshot: new SourceSnapshot(path, source), BelongsToProject: belongsToProject);
                }).ToArray();
            if (files.Length == 0 || files.Any(file => file.Facts.ContainsDiagnostics)) return null;
            var hasGlobalUsingAlias = files.Any(file =>
                file.Facts.Usings.Any(item => item.IsGlobal && item.HasAlias));
            var declarations = files.SelectMany(file =>
            {
                var hasUsingAlias = hasGlobalUsingAlias || file.Facts.Usings.Any(item => item.HasAlias);
                var hasNonGlobalUsingImport = file.Facts.Usings.Any(item => !item.IsGlobal && !item.HasAlias);
                return file.Facts.Types.Select(type =>
                    new SourceDeclaration(type, file.Facts.ContainsDirectives, hasUsingAlias, hasNonGlobalUsingImport,
                        file.BelongsToProject));
            }).ToArray();
            var tests = declarations.SelectMany(declaration => declaration.Type.TestMethodNames
                .Select(name => declaration.Type.QualifiedName + "." + name)).ToArray();
            // With no recognised tests, this may be another framework or custom-attribute-only project.
            if (tests.Length == 0) return null;

            var ownerIdentities = declarations.Where(declaration => declaration.BelongsToProject)
                .GroupBy(declaration => declaration.Type.QualifiedName, StringComparer.Ordinal)
                .Where(parts => parts.Any(part => !part.Type.TestMethodNames.IsEmpty) &&
                    parts.All(part => part.Type.IsClassOrNonStructRecord &&
                        part.Type.Shape is { IsNested: false, HasTypeParameters: false }))
                .Select(parts => parts.Key).ToHashSet(StringComparer.Ordinal);
            return new(
                files.Where(file => file.Facts.ContainsDirectives).Select(file => file.Snapshot.Text).ToArray(),
                declarations, tests, ownerIdentities,
                files.Where(file => file.BelongsToProject &&
                    file.Facts.Types.Any(type => ownerIdentities.Contains(type.QualifiedName)))
                    .Select(file => file.Snapshot).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed record SourceDeclaration(FocusedEvidenceDeclarationFacts.DeclaredType Type,
        bool ContainsDirectives, bool HasUsingAlias, bool HasNonGlobalUsingImport, bool BelongsToProject);

    private sealed record SourceSnapshot(string Path, string Text);

    private sealed record Discovery(IReadOnlyList<string> DirectiveTexts,
        IReadOnlyList<SourceDeclaration> Declarations, IReadOnlyList<string> TestNames,
        IReadOnlySet<string> OwnerIdentities, IReadOnlyList<SourceSnapshot> OwnerSources)
    {
        private readonly ILookup<string, SourceDeclaration>
            _declarationsByIdentity = Declarations.ToLookup(declaration => declaration.Type.QualifiedName, StringComparer.Ordinal);
        private readonly ILookup<string, SourceDeclaration>
            _declarationsBySimpleName = Declarations.ToLookup(declaration => declaration.Type.SimpleName, StringComparer.Ordinal);
        private readonly Dictionary<string, TypeDeclarationSyntax[]> _parsedOwnerSources = new(StringComparer.Ordinal);

        internal bool ProvesTestless(string selector)
        {
            // A substring-only match does not prove the named class is testless. Keep the
            // original selector so downstream guards can still inspect its merge-base identity.
            if (!Declarations.Any(declaration =>
                FocusedEvidenceParsedRootCache.FocusedEvidenceTypeMatches(declaration.Type.Name, selector))) return false;
            if (TestNames.Any(name => name.Contains(selector, StringComparison.OrdinalIgnoreCase))) return false;
            if (HasConditionalMatch(selector)) return false;
            var matches = MatchingIdentities(selector).ToArray();
            if (matches.Length == 0) return false;
            var onPath = new HashSet<string>(StringComparer.Ordinal);
            var proven = new HashSet<string>(StringComparer.Ordinal);
            return matches.All(identity => IdentityProvesTestless(identity.Key, onPath, proven));
        }

        private IEnumerable<IGrouping<string, SourceDeclaration>> MatchingIdentities(string selector) =>
            _declarationsByIdentity.Where(identity => identity.Key.Contains(selector, StringComparison.OrdinalIgnoreCase));

        internal string[] FindOwners(string selector)
        {
            var helpers = MatchingIdentities(selector).SelectMany(identity => identity)
                .Where(declaration => declaration.BelongsToProject).ToArray();
            if (helpers.Length == 0) return [];
            var helperIdentities = helpers.Select(declaration => declaration.Type.QualifiedName).ToHashSet(StringComparer.Ordinal);
            var helperNames = helpers.Select(declaration => declaration.Type.SimpleName).ToHashSet(StringComparer.Ordinal);
            var owners = OwnerIdentities.Where(owner => DerivesFromAny(owner, helperIdentities))
                .ToHashSet(StringComparer.Ordinal);

            foreach (var source in OwnerSources)
            {
                // Escaped identifiers can have the requested ValueText without the literal name in the snapshot.
                if (!helperNames.Any(name => source.Text.Contains(name, StringComparison.Ordinal)) &&
                    !source.Text.Contains(@"\u", StringComparison.Ordinal) &&
                    !source.Text.Contains(@"\U", StringComparison.Ordinal)) continue;

                if (!_parsedOwnerSources.TryGetValue(source.Path, out var declarations))
                {
                    FocusedEvidenceParsedRootCache.RecordParse(source.Path);
                    declarations = CSharpSyntaxTree.ParseText(source.Text).GetRoot()
                        .DescendantNodes().OfType<TypeDeclarationSyntax>().ToArray();
                    _parsedOwnerSources.Add(source.Path, declarations);
                }

                foreach (var declaration in declarations)
                {
                    var identity = FocusedEvidenceParsedRootCache.GetDeclaredTypeName(declaration).QualifiedName;
                    if (OwnerIdentities.Contains(identity) && !owners.Contains(identity) &&
                        declaration.DescendantTokens().Any(token =>
                            token.IsKind(SyntaxKind.IdentifierToken) && helperNames.Contains(token.ValueText)))
                        owners.Add(identity);
                }
            }

            return owners.Order(StringComparer.Ordinal).ToArray();
        }

        private bool DerivesFromAny(string identity, IReadOnlySet<string> helpers)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>();
            pending.Push(identity);
            while (pending.TryPop(out var current))
            {
                if (!visited.Add(current)) continue;
                foreach (var declaration in _declarationsByIdentity[current])
                {
                    if (!declaration.BelongsToProject || declaration.HasUsingAlias ||
                        declaration.Type.Shape.BaseTypeNames.IsDefaultOrEmpty) continue;
                    foreach (var name in declaration.Type.Shape.BaseTypeNames)
                    {
                        if (ResolveBase(name, declaration) is not { } baseIdentity) continue;
                        if (helpers.Contains(baseIdentity)) return true;
                        pending.Push(baseIdentity);
                    }
                }
            }
            return false;
        }

        private bool IdentityProvesTestless(string identity, HashSet<string> onPath, HashSet<string> proven)
        {
            if (proven.Contains(identity)) return true;
            if (!onPath.Add(identity)) return false;

            var testless = _declarationsByIdentity[identity].All(declaration =>
                !declaration.ContainsDirectives &&
                declaration.Type.TestMethodNames.IsEmpty &&
                !declaration.Type.MethodAttributeNames.Any(CouldDeclareTest) &&
                // An alias can hide a test attribute even on a declaration without a base list.
                (!declaration.HasUsingAlias || declaration.Type.MethodAttributeNames.IsEmpty) &&
                (!declaration.Type.HasBaseList ||
                    // The using facts record alias presence without the identifier needed to bind a base.
                    !declaration.HasUsingAlias &&
                    declaration.Type.Shape is { } shape && !shape.BaseTypeNames.IsDefaultOrEmpty &&
                    shape.BaseTypeNames.All(baseName => ResolveBase(baseName, declaration) is { } baseIdentity &&
                        IdentityProvesTestless(baseIdentity, onPath, proven))));

            onPath.Remove(identity);
            if (testless) proven.Add(identity);
            return testless;
        }

        private string? ResolveBase(string baseName, SourceDeclaration source)
        {
            var name = baseName.Trim();
            if (HasConditionalMatch(name)) return null;
            var isQualified = name.Contains('.');
            var declaringType = source.Type;
            var declaringIdentity = declaringType.QualifiedName;
            // A namespace-local import can bind the qualifier before lookup reaches global members.
            // The using facts give neither the import's scope nor the members it exposes.
            if (isQualified && ((source.HasNonGlobalUsingImport && declaringIdentity.Contains('.')) ||
                MayBindRelativeBase(name, declaringIdentity))) return null;
            var candidates = isQualified
                ? _declarationsByIdentity[name]
                : _declarationsBySimpleName[name];
            var identities = candidates.Select(declaration => declaration.Type.QualifiedName)
                .Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (identities.Length != 1) return null;

            var identity = identities[0];
            if (!isQualified)
            {
                // Import scopes and inherited nested members are outside these source facts.
                var namespacePrefix = declaringIdentity[..(declaringIdentity.LastIndexOf('.') + 1)];
                if (declaringType.Shape.IsNested ||
                    !identity.Equals(namespacePrefix + name, StringComparison.Ordinal)) return null;
            }
            return _declarationsByIdentity[identity].All(declaration =>
                declaration.Type.IsClassOrNonStructRecord && declaration.Type.Shape is { HasTypeParameters: false } shape &&
                (isQualified || !shape.IsNested))
                ? identity : null;
        }

        private bool MayBindRelativeBase(string name, string declaringIdentity)
        {
            for (var end = declaringIdentity.LastIndexOf('.'); end > 0;
                end = declaringIdentity.LastIndexOf('.', end - 1))
            {
                // An enclosing type can expose inherited nested types in this scope.
                if (_declarationsByIdentity[declaringIdentity[..end]].Any(declaration => declaration.Type.HasBaseList))
                    return true;

                // A relative qualifier can be a type whose remaining members are inherited.
                var relativeIdentity = declaringIdentity[..(end + 1)] + name;
                for (var length = relativeIdentity.Length; length > end;
                    length = relativeIdentity.LastIndexOf('.', length - 1))
                {
                    if (_declarationsByIdentity.Contains(relativeIdentity[..length])) return true;
                }
            }
            return false;
        }

        private bool HasConditionalMatch(string name)
        {
            // Disabled conditional text may hide a partial declaration or another match.
            var segments = name.Split('.');
            return DirectiveTexts.Any(text => segments.All(segment =>
                text.Contains(segment, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private static bool CouldDeclareTest(string name)
    {
        if (FocusedEvidenceMethodResolver.IsTestAttribute(name)) return true;
        var simpleName = name.Split('.').Last();
        if (simpleName.EndsWith("Attribute", StringComparison.Ordinal)) simpleName = simpleName[..^9];
        // A custom Fact/Theory subclass is uncertainty, without expanding test recognition.
        return simpleName.EndsWith("Fact", StringComparison.Ordinal) || simpleName.EndsWith("Theory", StringComparison.Ordinal);
    }
}
