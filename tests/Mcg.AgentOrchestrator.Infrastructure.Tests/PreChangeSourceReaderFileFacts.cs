using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Frozen syntax-only guard facts from 665440c48 for selection replay parity.
internal static class PreChangeSourceReaderFileFacts
{
    private const string IndexerName = "this[]";
    private const string ImplicitConversionName = "operator implicit";
    private const string ExplicitConversionName = "operator explicit";

    internal static IEnumerable<SyntaxNode> Declarations(SyntaxNode root) => root.DescendantNodes()
        .Where(node => node is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax ||
            node is VariableDeclaratorSyntax { Parent: { Parent: BaseFieldDeclarationSyntax } });

    internal static string RelativePath(ImpactReplayTestSourceIndex sources, SyntaxTree tree) =>
        (sources.RepositoryRoot is { } root && System.IO.Path.IsPathRooted(tree.FilePath)
            ? System.IO.Path.GetRelativePath(root, tree.FilePath) : tree.FilePath).Replace('\\', '/');

    internal static SourceReaderFileFacts Describe(ImpactReplayTestSourceIndex sources, SyntaxTree tree)
    {
        var root = tree.GetRoot();
        var nodes = root.DescendantNodes().ToArray();
        var references = root.DescendantTokens().Where(token => token.IsKind(SyntaxKind.IdentifierToken))
            .Select(token => token.ValueText).Concat(nodes.SelectMany(ImplicitReferences))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // These causes cannot be bounded by declaration/reference names in either changed version.
        var unbounded = nodes.Any(node => node is BaseTypeDeclarationSyntax and not
                (ClassDeclarationSyntax or StructDeclarationSyntax or InterfaceDeclarationSyntax or
                    EnumDeclarationSyntax or RecordDeclarationSyntax) ||
            node is UsingDirectiveSyntax directive && directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)) ||
            references.Any(name => IsCollectionBuilder(name) || name is
                "InterpolatedStringHandler" or "InterpolatedStringHandlerAttribute" or
                "AsyncMethodBuilder" or "AsyncMethodBuilderAttribute");
        var contentHash = Hash(tree.GetText().ToString());
        var scanPositions = nodes.OfType<InvocationExpressionSyntax>()
            .Where(AssemblyScanningGuardTestClasses.IsScanSite).Select(call => call.SpanStart).Distinct().ToArray();
        return new(RelativePath(sources, tree), contentHash,
            nodes.OfType<ClassDeclarationSyntax>().Any(type => type.Identifier.ValueText == "RepositorySourceSnapshotCache"),
            unbounded, GetDeclaredNames(nodes), references, GetDeclarationShapes(nodes), [],
            nodes.OfType<ClassDeclarationSyntax>().Select(type => new SourceReaderFileFacts.TypeFact("", ImpactReplayTestSourceIndex.ClassName(type),
                null, type.BaseList?.WithoutTrivia().ToFullString() ?? "")).ToArray(), [])
        {
            AssemblyScans = scanPositions.Length == 0 ? null : new(contentHash, tree.Length, scanPositions),
        };
    }

    // Include namespace segments and attribute shorthand as conservative invalidation names.
    private static string[] GetDeclaredNames(IEnumerable<SyntaxNode> nodes) =>
        nodes.SelectMany(node => node switch
        {
            RecordDeclarationSyntax record => RecordNames(record),
            BaseTypeDeclarationSyntax type => new[] { type.Identifier.ValueText },
            DelegateDeclarationSyntax type => new[] { type.Identifier.ValueText },
            OperatorDeclarationSyntax op => new[] { OperatorName(op.OperatorToken.Text) },
            ConversionOperatorDeclarationSyntax conversion => new[] { OperatorName(conversion.ImplicitOrExplicitKeyword.Text) },
            IndexerDeclarationSyntax => new[] { IndexerName },
            MethodDeclarationSyntax method => new[] { method.Identifier.ValueText },
            PropertyDeclarationSyntax property => new[] { property.Identifier.ValueText },
            EventDeclarationSyntax member => new[] { member.Identifier.ValueText },
            VariableDeclaratorSyntax variable => new[] { variable.Identifier.ValueText },
            EnumMemberDeclarationSyntax member => new[] { member.Identifier.ValueText },
            BaseNamespaceDeclarationSyntax space => space.Name.DescendantTokens()
                .Where(token => token.IsKind(SyntaxKind.IdentifierToken)).Select(token => token.ValueText),
            _ => Enumerable.Empty<string>()
        }).Where(name => !string.IsNullOrWhiteSpace(name)).SelectMany(NameVariants)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string OperatorName(string token) => "operator " + token;

    private static IEnumerable<string> RecordNames(RecordDeclarationSyntax record)
    {
        yield return record.Identifier.ValueText;
        yield return "operator ==";
        yield return "operator !=";
        if (record.ParameterList is not { } parameters) yield break;
        yield return "Deconstruct";
        foreach (var parameter in parameters.Parameters) yield return parameter.Identifier.ValueText;
    }

    private static string[] NameVariants(string name) =>
        name.Length > 9 && name.EndsWith("Attribute", StringComparison.Ordinal) ? [name, name[..^9]] : [name];

    private static string[] GetDeclarationShapes(IEnumerable<SyntaxNode> nodes) =>
        nodes.Where(node => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or BaseNamespaceDeclarationSyntax ||
                node is ConstructorDeclarationSyntax or TypeParameterConstraintClauseSyntax or EnumMemberDeclarationSyntax ||
                node is OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or IndexerDeclarationSyntax ||
                node is PropertyDeclarationSyntax property && property.Modifiers.Any(SyntaxKind.RequiredKeyword) ||
                node is FieldDeclarationSyntax field && (field.Modifiers.Any(SyntaxKind.ConstKeyword) ||
                    field.Modifiers.Any(SyntaxKind.RequiredKeyword)))
            .Select(DeclarationShape).Order(StringComparer.Ordinal).ToArray();

    // Syntax-only declaration shape: scope, kind, name, arity and accessibility can all change lookup
    // inside an unchanged member signature. Constant values also flow through unchanged declarations
    // into overload resolution. Constructor availability, required members and constraints affect
    // generic overload eligibility through unchanged intermediary signatures as well.
    // These are invalidation facts, not persisted symbol IDs.
    private static string DeclarationShape(SyntaxNode declaration) => string.Join("/",
        declaration.AncestorsAndSelf().Reverse().Select(node => node switch
        {
            BaseNamespaceDeclarationSyntax space => "namespace " + space.Name.WithoutTrivia().ToFullString(),
            BaseTypeDeclarationSyntax type => string.Concat(type.AttributeLists.Select(list => list.WithoutTrivia().ToFullString())) +
                $"{type.Kind()} {string.Join(" ", type.Modifiers.Select(token => token.ValueText))} " +
                $"{type.Identifier.ValueText}`{(type as TypeDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0}" +
                (type as TypeDeclarationSyntax)?.ParameterList?.WithoutTrivia().ToFullString() +
                (type is ClassDeclarationSyntax ? null : type.BaseList?.WithoutTrivia().ToFullString()),
            DelegateDeclarationSyntax type => type.WithoutTrivia().ToFullString(),
            OperatorDeclarationSyntax op => op.WithBody(null).WithExpressionBody(null)
                .WithSemicolonToken(default).WithoutTrivia().ToFullString(),
            ConversionOperatorDeclarationSyntax conversion => conversion.WithBody(null).WithExpressionBody(null)
                .WithSemicolonToken(default).WithoutTrivia().ToFullString(),
            IndexerDeclarationSyntax indexer => indexer.WithAccessorList(null).WithExpressionBody(null)
                .WithSemicolonToken(default).WithoutTrivia().ToFullString() + " " +
                string.Join(" ", indexer.AccessorList?.Accessors.Select(accessor =>
                    accessor.WithBody(null).WithExpressionBody(null).WithSemicolonToken(default)
                        .WithoutTrivia().ToFullString()) ?? []),
            ConstructorDeclarationSyntax constructor => constructor.WithBody(null).WithExpressionBody(null)
                .WithSemicolonToken(default).WithoutTrivia().ToFullString(),
            MethodDeclarationSyntax method => method.WithBody(null).WithExpressionBody(null)
                .WithSemicolonToken(default).WithoutTrivia().ToFullString(),
            TypeParameterConstraintClauseSyntax or EnumMemberDeclarationSyntax => node.WithoutTrivia().ToFullString(),
            PropertyDeclarationSyntax property when property.Modifiers.Any(SyntaxKind.RequiredKeyword) =>
                property.WithAccessorList(null).WithExpressionBody(null).WithInitializer(null)
                    .WithSemicolonToken(default).WithoutTrivia().ToFullString(),
            FieldDeclarationSyntax field when field.Modifiers.Any(SyntaxKind.ConstKeyword) ||
                    field.Modifiers.Any(SyntaxKind.RequiredKeyword) => field.WithoutTrivia().ToFullString(),
            _ => null
        }).Where(part => part is not null));

    private static bool ImplicitBindingName(string name) => name is
        "GetEnumerator" or "Current" or "MoveNext" or "Dispose" or
        "GetAsyncEnumerator" or "MoveNextAsync" or "DisposeAsync" or
        "Deconstruct" or "GetAwaiter" or "IsCompleted" or "GetResult" or
        "OnCompleted" or "UnsafeOnCompleted" or "Invoke" or "Add" or
        "Slice" or "Length" or "Count" or "AppendLiteral" or "AppendFormatted" or
        "Select" or "SelectMany" or "Where" or "Join" or "GroupJoin" or "GroupBy" or
        "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" or "Cast";

    // Implicit syntax can bind members without an identifier token. Conservative names keep those
    // consumers in the same fixed-point dependency closure as explicit member references.
    private static string[] ImplicitReferences(SyntaxNode node) => node switch
    {
        CommonForEachStatementSyntax => ["GetEnumerator", "Current", "MoveNext", "Dispose",
            "GetAsyncEnumerator", "MoveNextAsync", "DisposeAsync", "GetAwaiter", "IsCompleted",
            "GetResult", "OnCompleted", "UnsafeOnCompleted", ImplicitConversionName, ExplicitConversionName],
        AwaitExpressionSyntax => ["GetAwaiter", "IsCompleted", "GetResult", "OnCompleted", "UnsafeOnCompleted"],
        UsingStatementSyntax => ["Dispose", "DisposeAsync", "GetAwaiter", "IsCompleted", "GetResult",
            "OnCompleted", "UnsafeOnCompleted"],
        LocalDeclarationStatementSyntax declaration when declaration.UsingKeyword.IsKind(SyntaxKind.UsingKeyword) =>
            ["Dispose", "DisposeAsync", "GetAwaiter", "IsCompleted", "GetResult", "OnCompleted", "UnsafeOnCompleted"],
        TupleExpressionSyntax or DeclarationExpressionSyntax or
            ParenthesizedVariableDesignationSyntax => ["Deconstruct"],
        // A positional pattern can also obtain elements through ITuple's indexer.
        PositionalPatternClauseSyntax => ["Deconstruct", IndexerName],
        CollectionExpressionSyntax => ["Add", "GetEnumerator", "Current", "MoveNext", "Dispose", "Count", "Length"],
        InitializerExpressionSyntax initializer when initializer.IsKind(SyntaxKind.CollectionInitializerExpression) => ["Add"],
        RangeExpressionSyntax => ["Length", "Count", "Slice"],
        ListPatternSyntax => ["Length", "Count", "Slice", IndexerName],
        ElementAccessExpressionSyntax or ElementBindingExpressionSyntax or ImplicitElementAccessSyntax => [IndexerName],
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalAndExpression) =>
            ["operator &", "operator true", "operator false"],
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalOrExpression) =>
            ["operator |", "operator true", "operator false"],
        BinaryExpressionSyntax binary when binary.Kind() is not
            (SyntaxKind.IsExpression or SyntaxKind.AsExpression or SyntaxKind.CoalesceExpression) =>
            [OperatorName(binary.OperatorToken.Text)],
        // The binary fallback can use a conversion when storing the result back into the left operand.
        AssignmentExpressionSyntax assignment when assignment.Kind() is not
            (SyntaxKind.SimpleAssignmentExpression or SyntaxKind.CoalesceAssignmentExpression) =>
            [OperatorName(assignment.OperatorToken.Text), OperatorName(assignment.OperatorToken.Text.TrimEnd('=')),
                ImplicitConversionName, ExplicitConversionName],
        PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.IndexExpression) => ["Length", "Count"],
        PrefixUnaryExpressionSyntax prefix when prefix.Kind() is not
            (SyntaxKind.AddressOfExpression or SyntaxKind.PointerIndirectionExpression) =>
            [OperatorName(prefix.OperatorToken.Text)],
        PostfixUnaryExpressionSyntax postfix when postfix.Kind() is
            SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression =>
            [OperatorName(postfix.OperatorToken.Text)],
        CastExpressionSyntax => [ImplicitConversionName, ExplicitConversionName],
        // Implicit conversions without dedicated syntax reach callers through declaration shapes.
        IfStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax { Condition: not null } or
            ConditionalExpressionSyntax or CatchFilterClauseSyntax or WhenClauseSyntax => ["operator true"],
        QueryExpressionSyntax => ["Select", "SelectMany", "Where", "Join", "GroupJoin", "GroupBy",
            "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Cast"],
        InterpolatedStringExpressionSyntax => ["AppendLiteral", "AppendFormatted"],
        _ => []
    };

    private static bool IsCollectionBuilder(string name) => name is "CollectionBuilder" or "CollectionBuilderAttribute";

    internal static string Hash(string text)
    {
        var bytes = new byte[checked(text.Length * sizeof(char))];
        for (var index = 0; index < text.Length; index++)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index * sizeof(char)), text[index]);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

}
