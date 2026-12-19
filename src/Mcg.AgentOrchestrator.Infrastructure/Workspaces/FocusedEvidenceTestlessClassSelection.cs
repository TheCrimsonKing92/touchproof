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
            foreach (var token in filter.Tokens)
            {
                if (token.Kind == FocusedEvidenceTokenKind.Class && discovery?.ProvesTestless(token.Value) == true)
                    omissions.Add(new(item.Target, item.Project, token.Value, ["declares-no-tests"]));
                else
                    retained.Add(token);
            }
            if (retained.Count == filter.Tokens.Count)
                result.Add(item);
            else if (retained.Any(token => token.Kind == FocusedEvidenceTokenKind.Class))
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
            var files = FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(worktreePath, project)
                .Select(path =>
                {
                    var facts = store.Read(path, worktreePath, out var source);
                    return (Facts: facts, DirectiveText: facts.ContainsDirectives ? source : null);
                }).ToArray();
            if (files.Length == 0 || files.Any(file => file.Facts.ContainsDiagnostics)) return null;
            var hasGlobalUsingAlias = files.Any(file =>
                file.Facts.Usings.Any(item => item.IsGlobal && item.HasAlias));
            var declarations = files.SelectMany(file =>
            {
                var hasUsingAlias = hasGlobalUsingAlias || file.Facts.Usings.Any(item => item.HasAlias);
                return file.Facts.Types.Select(type => (Type: type, file.Facts.ContainsDirectives, HasUsingAlias: hasUsingAlias));
            }).ToArray();
            var tests = declarations.SelectMany(declaration => declaration.Type.TestMethodNames
                .Select(name => declaration.Type.QualifiedName + "." + name)).ToArray();
            // With no recognised tests, this may be another framework or custom-attribute-only project.
            return tests.Length == 0 ? null : new(
                files.Select(file => file.DirectiveText).OfType<string>().ToArray(), declarations, tests);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed record Discovery(IReadOnlyList<string> DirectiveTexts,
        IReadOnlyList<(FocusedEvidenceDeclarationFacts.DeclaredType Type, bool ContainsDirectives, bool HasUsingAlias)> Declarations,
        IReadOnlyList<string> TestNames)
    {
        private readonly ILookup<string, (FocusedEvidenceDeclarationFacts.DeclaredType Type, bool ContainsDirectives, bool HasUsingAlias)>
            _declarationsByIdentity = Declarations.ToLookup(declaration => declaration.Type.QualifiedName, StringComparer.Ordinal);

        internal bool ProvesTestless(string selector)
        {
            // A substring-only match does not prove the named class is testless. Keep the
            // original selector so downstream guards can still inspect its merge-base identity.
            if (!Declarations.Any(declaration =>
                FocusedEvidenceParsedRootCache.FocusedEvidenceTypeMatches(declaration.Type.Name, selector))) return false;
            if (TestNames.Any(name => name.Contains(selector, StringComparison.OrdinalIgnoreCase))) return false;
            if (HasConditionalMatch(selector)) return false;
            var matches = _declarationsByIdentity.Where(identity => identity.Key
                .Contains(selector, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0) return false;
            var onPath = new HashSet<string>(StringComparer.Ordinal);
            var proven = new HashSet<string>(StringComparer.Ordinal);
            return matches.All(identity => IdentityProvesTestless(identity.Key, onPath, proven));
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
                    shape.BaseTypeNames.All(baseName => ResolveBase(baseName, declaration.Type) is { } baseIdentity &&
                        IdentityProvesTestless(baseIdentity, onPath, proven))));

            onPath.Remove(identity);
            if (testless) proven.Add(identity);
            return testless;
        }

        private string? ResolveBase(string baseName, FocusedEvidenceDeclarationFacts.DeclaredType declaringType)
        {
            var name = baseName.Trim();
            if (HasConditionalMatch(name)) return null;
            var isQualified = name.Contains('.');
            var declaringIdentity = declaringType.QualifiedName;
            if (isQualified && MayBindRelativeBase(name, declaringIdentity)) return null;
            var candidates = isQualified
                ? _declarationsByIdentity[name]
                : Declarations.Where(declaration => declaration.Type.SimpleName.Equals(name, StringComparison.Ordinal));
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
