using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptanceTestClassSourceScanner;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptanceTestClassSourceScannerFactAncestry;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Frozen pre-optimization walks over file-local class inventory and fact ancestry.
internal static class PreChangeAcceptanceTestClassExtraction
{
    internal static FileExtract ExtractText(string text) => ExtractRoot(CSharpSyntaxTree.ParseText(text).GetRoot());

    private static FileExtract ExtractRoot(SyntaxNode root)
    {
        var constants = root.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .Where(field => field.Parent is ClassDeclarationSyntax)
            .Where(field => field.Modifiers.Any(SyntaxKind.ConstKeyword) &&
                            field.Declaration.Type.ToString() == "string")
            .SelectMany(field => field.Declaration.Variables.Select(variable => new
            {
                Owner = ((ClassDeclarationSyntax)field.Parent!).Identifier.ValueText,
                Variable = variable
            }))
            .Where(item => item.Variable.Initializer?.Value is LiteralExpressionSyntax)
            .Select(item => new ConstantExtract($"{item.Owner}.{item.Variable.Identifier.ValueText}",
                ((LiteralExpressionSyntax)item.Variable.Initializer!.Value).Token.ValueText))
            .ToArray();

        var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Select(node => new ClassExtract(
                NameOf(node),
                node.Identifier.ValueText,
                node.Modifiers.Any(SyntaxKind.AbstractKeyword),
                node.BaseList?.Types.FirstOrDefault()?.Type.ToString().Split('.').Last(),
                HasFacts(node),
                ExtractCollection(node),
                ExtractTraits(node.AttributeLists, null).Concat(node.Members.OfType<MethodDeclarationSyntax>()
                    .SelectMany(method => ExtractTraits(method.AttributeLists, method.Identifier.ValueText))).ToArray()))
            .ToArray();
        return new FileExtract(constants, classes, ExtractAncestry(root));
    }

    internal static string NameOf(ClassDeclarationSyntax node)
    {
        var namespaces = node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Reverse().Select(item => item.Name.ToString());
        var containing = node.Ancestors().OfType<ClassDeclarationSyntax>()
            .Reverse().Select(item => item.Identifier.ValueText);
        var typeName = string.Join("+", containing.Append(node.Identifier.ValueText));
        return string.Join(".", namespaces.Append(typeName));
    }

    private static bool HasFacts(ClassDeclarationSyntax node) =>
        node.Members.OfType<MethodDeclarationSyntax>().Any(method =>
            method.AttributeLists.SelectMany(list => list.Attributes).Any(attribute =>
                attribute.Name.ToString().Split('.').Last() is "Fact" or "FactAttribute" or
                    "Theory" or "TheoryAttribute"));

    private static CollectionExpression ExtractCollection(ClassDeclarationSyntax node)
    {
        var attribute = node.AttributeLists.SelectMany(list => list.Attributes)
            .FirstOrDefault(item => item.Name.ToString().Split('.').Last() is "Collection" or "CollectionAttribute");
        if (attribute is null)
        {
            return new(CollectionExpressionKind.None, null);
        }
        return ExtractExpression(attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression);
    }

    private static IEnumerable<TraitExtract> ExtractTraits(SyntaxList<AttributeListSyntax> lists, string? method) =>
        lists.SelectMany(list => list.Attributes)
            .Where(item => item.Name.ToString().Split('.').Last() is "Trait" or "TraitAttribute")
            .Select(item => new TraitExtract(
                ExtractExpression(item.ArgumentList?.Arguments.FirstOrDefault()?.Expression),
                ExtractExpression(item.ArgumentList?.Arguments.ElementAtOrDefault(1)?.Expression), method));

    private static CollectionExpression ExtractExpression(ExpressionSyntax? expression) =>
        expression switch
        {
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) =>
                new(CollectionExpressionKind.Literal, literal.Token.ValueText),
            InvocationExpressionSyntax invocation when invocation.Expression.ToString() == "nameof" =>
                new(CollectionExpressionKind.NameOf,
                    invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString().Split('.').Last()),
            MemberAccessExpressionSyntax member => new(CollectionExpressionKind.Member, member.ToString()),
            IdentifierNameSyntax identifier => new(CollectionExpressionKind.Identifier, identifier.Identifier.ValueText),
            _ => new(CollectionExpressionKind.Unresolvable, null)
        };

    internal static AncestryFile ExtractAncestry(SyntaxNode root)
    {
        var globals = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
            .Where(item => item.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
            .Select(ExtractUsing).ToArray();
        var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>().Select(node =>
        {
            var fullName = AcceptanceTestClassSourceScanner.NameOf(node);
            var directives = node.Ancestors().Where(item => item is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax)
                .ToDictionary(item => NamespaceOf(item), item => (IReadOnlyList<AncestryUsing>)(item switch
                {
                    BaseNamespaceDeclarationSyntax ns => ns.Usings,
                    CompilationUnitSyntax unit => unit.Usings,
                    _ => default
                }).Where(item => !item.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
                .Select(ExtractUsing).ToArray(), StringComparer.Ordinal);
            var lookupName = fullName.Replace('+', '.');
            var scopes = Prefixes(lookupName).Select(prefix => new AncestryScope(prefix,
                directives.GetValueOrDefault(prefix) ?? [])).ToArray();
            return new AncestryClass(fullName, lookupName, node.BaseList?.Types.FirstOrDefault()?.Type.ToString(),
                node.Members.OfType<MethodDeclarationSyntax>()
                    .SelectMany(method => method.AttributeLists.SelectMany(list => list.Attributes))
                    .Select(attribute => attribute.Name.ToString()).ToArray(), scopes);
        }).ToArray();
        return new(classes, globals);
    }

    private static AncestryUsing ExtractUsing(UsingDirectiveSyntax node) =>
        new(node.Name?.ToString() ?? "", node.Alias?.Name.Identifier.ValueText);

    private static string NamespaceOf(SyntaxNode node) => string.Join(".", node.AncestorsAndSelf()
        .OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(item => item.Name.ToString()));

    private static IEnumerable<string> Prefixes(string name)
    {
        while (name.Length > 0)
        {
            yield return name;
            var separator = name.LastIndexOf('.');
            name = separator < 0 ? "" : name[..separator];
        }
        yield return "";
    }

}
