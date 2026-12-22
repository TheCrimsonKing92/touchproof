using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainVerificationUnrunnableClassProof
{
    internal enum Reason
    {
        Runnable,
        SkippedByDeclaration,
        Undiscoverable,
    }

    private sealed record Declaration(string Path, FocusedEvidenceDeclarationFacts File,
        FocusedEvidenceDeclarationFacts.DeclaredType Type);

    private readonly ILookup<string, Declaration> _types;
    private readonly HashSet<string> _simpleTypeNames;
    private readonly HashSet<string> _qualifiedTypeNames;
    private readonly HashSet<string> _xunitShadowScopes;
    private readonly bool _hasGlobalAlias;
    private readonly bool _hasGlobalXunitUsing;
    private readonly Lazy<HashSet<string>> _conditionalIdentifiers;

    internal MainVerificationUnrunnableClassProof(IEnumerable<(string Path, FocusedEvidenceDeclarationFacts Facts)> files)
    {
        var sources = files.ToArray();
        _types = sources.SelectMany(file => file.Facts.Types.Select(type => new Declaration(file.Path, file.Facts, type)))
            .ToLookup(part => part.Type.QualifiedName, StringComparer.Ordinal);
        _simpleTypeNames = _types.SelectMany(parts => parts.Select(part => NormalizeAttributeName(part.Type.SimpleName)))
            .ToHashSet(StringComparer.Ordinal);
        _qualifiedTypeNames = _types.Select(parts => NormalizeAttributeName(parts.Key)).ToHashSet(StringComparer.Ordinal);
        _xunitShadowScopes = _types.Select(parts => parts.Key)
            .Where(name => name.Contains("Xunit", StringComparison.Ordinal) || name.Contains('\\'))
            .SelectMany(XunitShadowScopes).ToHashSet(StringComparer.Ordinal);
        _hasGlobalAlias = sources.Any(file => file.Facts.Usings.Any(item => item is { IsGlobal: true, HasAlias: true }));
        _hasGlobalXunitUsing = sources.Any(file => !file.Facts.ContainsDirectives && !file.Facts.ContainsDiagnostics &&
            file.Facts.Usings.Any(item => item is { IsGlobal: true, HasAlias: false, Name: "Xunit" }));
        _conditionalIdentifiers = new(() => sources.Where(file => file.Facts.ContainsDirectives)
            .SelectMany(file => CSharpSourceFileRootReader.Read(file.Path).DescendantTrivia())
            .Where(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia))
            .SelectMany(trivia => SyntaxFactory.ParseTokens(trivia.ToString()))
            .Where(token => token.IsKind(SyntaxKind.IdentifierToken))
            .Select(token => token.ValueText)
            .ToHashSet(StringComparer.Ordinal));
    }

    internal Reason Classify(string inventoryName)
    {
        // The inventory uses '+' for nesting, while declaration facts use '.'.
        var qualifiedName = inventoryName.Replace('+', '.');
        var nested = inventoryName.Contains('+');
        var parts = _types[qualifiedName].ToArray();
        if (parts.Length == 0 || parts.Any(part => !part.Type.IsClassOrNonStructRecord ||
                part.Type.Shape.IsNested != nested))
            return Reason.Runnable;

        var undiscoverable = parts.Any(part => part.Type.Shape.IsAbstract);
        var enclosingTypes = new List<Declaration[]>();
        for (var separator = inventoryName.LastIndexOf('+'); separator >= 0;
             separator = inventoryName.LastIndexOf('+', separator - 1))
        {
            var enclosing = _types[qualifiedName[..separator]].ToArray();
            if (enclosing.Length == 0)
                return Reason.Runnable;

            enclosingTypes.Add(enclosing);
            // A partial type may declare its accessibility on only one part.
            undiscoverable |= !enclosing.Any(part => part.Type.Shape.IsPublic);
        }

        try
        {
            if (undiscoverable)
                return ReadCompleteType(parts) is not null && enclosingTypes.All(type => ReadCompleteType(type) is not null)
                    ? Reason.Undiscoverable : Reason.Runnable;

            if (_hasGlobalAlias || parts.Any(part => IsUnresolved(part) ||
                    part.Type.Shape.Methods.Any(method => method.Attributes.Any(attribute =>
                        !IsKnownAttribute(attribute.Name, part, onMethod: true)))) ||
                enclosingTypes.Any(type => type.Any(IsUnresolved)))
                return Reason.Runnable;

            var declarations = ReadCompleteType(parts);
            if (declarations is null || enclosingTypes.Any(type => ReadCompleteType(type) is null))
                return Reason.Runnable;

            return AllTestsAreStaticallySkipped(inventoryName, declarations)
                ? Reason.SkippedByDeclaration : Reason.Runnable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Reason.Runnable;
        }
    }

    private bool IsUnresolved(Declaration part) =>
        part.File.ContainsDiagnostics || part.File.ContainsDirectives ||
        part.File.Usings.Any(item => item.HasAlias) || part.Type.HasBaseList || part.Type.Shape.HasTypeParameters ||
        part.Type.Shape.Attributes.Any(attribute => !IsKnownAttribute(attribute.Name, part, onMethod: false));

    private List<TypeDeclarationSyntax>? ReadCompleteType(Declaration[] parts)
    {
        var declarations = new List<TypeDeclarationSyntax>();
        var qualifiedName = parts[0].Type.QualifiedName;
        foreach (var file in parts.GroupBy(part => part.Path))
        {
            var matches = CSharpSourceFileRootReader.Read(file.Key).DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Where(type => FocusedEvidenceParsedRootCache.GetDeclaredTypeName(type).QualifiedName == qualifiedName)
                .ToArray();
            if (matches.Length != file.Count() || matches.Any(HasConditionalHeader))
                return null;
            declarations.AddRange(matches);
        }

        // Disabled code can add a partial declaration or replace a non-partial declaration.
        var partials = declarations.Count(type => type.Modifiers.Any(SyntaxKind.PartialKeyword));
        if ((declarations.Count > 1 && partials != declarations.Count) ||
            _conditionalIdentifiers.Value.Contains(parts[0].Type.SimpleName))
            return null;

        return declarations;
    }

    // Conditional modifiers can change discoverability even when the type name is present in both configurations.
    private static bool HasConditionalHeader(TypeDeclarationSyntax type) => type.ContainsDirectives &&
        type.DescendantTrivia(TextSpan.FromBounds(type.FullSpan.Start, type.Identifier.SpanStart)).Any(trivia =>
            trivia.IsKind(SyntaxKind.DisabledTextTrivia) ||
            (trivia.SpanStart >= type.SpanStart && trivia.GetStructure() is DirectiveTriviaSyntax));

    private bool AllTestsAreStaticallySkipped(string inventoryName, List<TypeDeclarationSyntax> declarations)
    {
        var foundTest = false;
        var xunitMayBeShadowed = XunitMayBeShadowed(inventoryName.Replace('+', '.'));
        foreach (var type in declarations)
        {
            if (type is not ClassDeclarationSyntax candidate || AcceptanceTestClassSourceScanner.NameOf(candidate) != inventoryName)
                return false;

            var hasXunitUsing = _hasGlobalXunitUsing || candidate.Ancestors().Any(ancestor => ancestor switch
            {
                BaseNamespaceDeclarationSyntax ns => ns.Usings.Any(IsXunitUsing),
                CompilationUnitSyntax root => root.Usings.Any(IsXunitUsing),
                _ => false,
            });
            foreach (var method in candidate.Members.OfType<MethodDeclarationSyntax>())
            {
                var attributes = method.AttributeLists.SelectMany(list => list.Attributes).ToArray();
                var names = attributes.Select(attribute =>
                    XunitAttributeName(attribute.Name.ToString(), hasXunitUsing, xunitMayBeShadowed)).ToArray();
                if (names.Any(name => !IsKnownAttribute(name, onMethod: true)))
                    return false;
                var tests = attributes.Where((_, index) => names[index] is "Fact" or "Theory").ToArray();
                if (tests.Length == 0)
                    continue;
                if (tests is not [var test] || !HasPermanentSkip(test))
                    return false;

                foundTest = true;
            }
        }

        return foundTest;
    }

    private static bool IsXunitUsing(UsingDirectiveSyntax item) =>
        item.Alias is null && item.StaticKeyword.RawKind == 0 && item.Name?.ToString() == "Xunit";

    private bool IsKnownAttribute(string name, Declaration part, bool onMethod) =>
        IsKnownAttribute(XunitAttributeName(name, _hasGlobalXunitUsing || part.File.Usings.Any(item => item.Name == "Xunit"),
            XunitMayBeShadowed(part.Type.QualifiedName)), onMethod);

    private static bool IsKnownAttribute(string? name, bool onMethod) =>
        name switch
        {
            "Trait" => true,
            "Collection" => !onMethod,
            "Fact" or "Theory" or "InlineData" or "MemberData" or "ClassData" => onMethod,
            _ => false,
        };

    private string? XunitAttributeName(string name, bool hasXunitUsing, bool xunitMayBeShadowed)
    {
        const string xunitPrefix = "Xunit.";
        var normalized = NormalizeAttributeName(name);
        var global = normalized.StartsWith("global::", StringComparison.Ordinal);
        if (global)
            normalized = normalized["global::".Length..];
        var qualified = normalized.StartsWith(xunitPrefix, StringComparison.Ordinal);
        var simpleName = qualified ? normalized[xunitPrefix.Length..] : normalized;
        if (simpleName.IndexOfAny(['.', ':']) >= 0 || _qualifiedTypeNames.Contains(xunitPrefix + simpleName))
            return null;

        if (qualified)
            return global || !xunitMayBeShadowed ? simpleName : null;

        return !global && hasXunitUsing && !xunitMayBeShadowed && !_simpleTypeNames.Contains(simpleName)
            ? simpleName : null;
    }

    private bool XunitMayBeShadowed(string qualifiedTypeName)
    {
        // A namespace or type named Xunit can be enabled by a project symbol outside the current file.
        if (_simpleTypeNames.Contains("Xunit") || _conditionalIdentifiers.Value.Contains("Xunit"))
            return true;
        if (_xunitShadowScopes.Count == 0)
            return false;

        var segments = GetNameSegments(qualifiedTypeName);
        // Relative names can bind in the current namespace or any enclosing namespace.
        for (var length = segments.Length - 1; length > 0; length--)
        {
            if (_xunitShadowScopes.Contains(string.Join('.', segments, 0, length)))
                return true;
        }

        return false;
    }

    private static IEnumerable<string> XunitShadowScopes(string qualifiedTypeName)
    {
        var segments = GetNameSegments(qualifiedTypeName);
        for (var index = 1; index < segments.Length - 1; index++)
        {
            if (segments[index] == "Xunit")
                yield return string.Join('.', segments, 0, index);
        }
    }

    private static string[] GetNameSegments(string qualifiedTypeName) => SyntaxFactory.ParseTokens(qualifiedTypeName)
        .Where(token => token.ValueText.Length > 0 && !token.IsKind(SyntaxKind.DotToken))
        .Select(token => token.ValueText).ToArray();

    private static string NormalizeAttributeName(string name) => name.EndsWith("Attribute", StringComparison.Ordinal)
        ? name[..^"Attribute".Length] : name;

    private static bool HasPermanentSkip(AttributeSyntax test)
    {
        if (test.ArgumentList is not { } arguments || arguments.Arguments.Any(argument =>
                argument.NameEquals?.Name.Identifier.ValueText is "SkipUnless" or "SkipWhen"))
            return false;

        var skips = arguments.Arguments.Where(argument => argument.NameEquals?.Name.Identifier.ValueText == "Skip").ToArray();
        return skips is [{ Expression: LiteralExpressionSyntax literal }] &&
            literal.IsKind(SyntaxKind.StringLiteralExpression) && literal.Token.ValueText.Length > 0;
    }
}
