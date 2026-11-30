using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public sealed class MergeTrainReceiptTransitionOwnershipTests
{
    private const string Owner = "src/Mcg.AgentOrchestrator.Execution/Persistence/MergeTrainReceiptTransitions.cs";
    private static readonly Regex SqlWrite = new(
        """\b(?:INSERT(?:\s+OR\s+\w+)?\s+INTO|REPLACE\s+INTO|UPDATE(?:\s+OR\s+\w+)?|DELETE\s+FROM|MERGE\s+INTO)\s+(?:(?:\w+|"[^"]+"|\[[^\]]+\]|\x60[^\x60]+\x60)\s*\.\s*)?["\[\x60]?merge_train_(?:receipts|landings|receipt_members|pair_suppressions|implicated_candidates|guard_renewals)\b""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] HoldCollections =
        ["_heldTicks", "_receiptHoldStates", "_reportedStaleMergeTrainReceiptIds", "reportedStaleReceiptIds"];

    [Fact]
    public void ApplyIsDeclaredInPersistenceAndOnlyUsesSuppliedTimeAndState()
    {
        var source = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), Owner));
        var (model, apply) = BindApply(source);
        Assert.Contains(apply.ParameterList.Parameters,
            parameter => parameter.Type?.ToString() == "DateTimeOffset" && parameter.Identifier.ValueText == "now");
        Assert.Empty(ApplyDependencies(model, apply));
    }

    [Theory]
    [InlineData("System.IO.FileInfo file = new(\"receipt.db\");", "new(\"receipt.db\")")]
    [InlineData("System.IO.FileInfo file = null!; _ = file.Exists;", "Exists")]
    public void PurityScanRecognizesExternalConstructionAndPropertyReads(string statement, string dependency)
    {
        var (model, apply) = BindApply($$"""
            internal class MergeTrainReceiptTransitions
            {
                internal record Decision();
                internal static Decision Apply(DateTimeOffset now)
                {
                    {{statement}}
                    return new();
                }
            }
            """);
        Assert.Equal(dependency, Assert.Single(ApplyDependencies(model, apply)));
    }

    private static (SemanticModel Model, MethodDeclarationSyntax Apply) BindApply(string source)
    {
        // Bind the file with the Execution project's implicit usings needed by Apply.
        var globals = CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.Linq;");
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path));
        var model = CSharpCompilation.Create("MergeTrainReceiptPurity", [globals, tree], references)
            .GetSemanticModel(tree);
        var owner = Assert.Single(tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Where(type => type.Identifier.ValueText == "MergeTrainReceiptTransitions"));
        var apply = Assert.Single(owner.Members.OfType<MethodDeclarationSyntax>()
            .Where(method => method.Identifier.ValueText == "Apply"));
        Assert.Empty(model.GetDiagnostics(apply.Span).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        return (model, apply);
    }

    private static IEnumerable<string> ApplyDependencies(SemanticModel model, MethodDeclarationSyntax apply)
    {
        var method = model.GetDeclaredSymbol(apply)!;
        foreach (var node in apply.DescendantNodes())
        {
            switch (node)
            {
                case BaseObjectCreationExpressionSyntax creation when
                    !IsTransitionRecord(model.GetTypeInfo(creation).Type, method.ContainingType):
                    yield return creation.ToString();
                    break;
                case InvocationExpressionSyntax call when
                    !IsPureCall(model.GetSymbolInfo(call).Symbol as IMethodSymbol, method):
                    yield return call.ToString();
                    break;
                case SimpleNameSyntax name:
                    var symbol = model.GetSymbolInfo(name).Symbol;
                    if (symbol is IPropertySymbol property && !IsStateProperty(property, method.ContainingType) ||
                        symbol is IFieldSymbol field && !IsTransitionConstant(field, method.ContainingType))
                        yield return name.ToString();
                    break;
            }
        }
    }

    private static bool IsTransitionRecord(ITypeSymbol? type, INamedTypeSymbol owner) =>
        type is { IsRecord: true } && SymbolEqualityComparer.Default.Equals(type.ContainingType, owner);

    private static bool IsStateProperty(IPropertySymbol property, INamedTypeSymbol owner) =>
        (IsTransitionRecord(property.ContainingType, owner) &&
         property.DeclaringSyntaxReferences.All(reference => reference.GetSyntax() is ParameterSyntax)) ||
        (property.Name == "Count" &&
         property.ContainingType.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IReadOnlyCollection<T>");

    private static bool IsTransitionConstant(IFieldSymbol field, INamedTypeSymbol owner) =>
        field.IsConst ||
        (field.IsReadOnly && SymbolEqualityComparer.Default.Equals(field.ContainingType, owner) &&
         field.Name is "MemberWaitBudget" or "PreparedRecoveryBudget" or "GuardExpiry");

    private static bool IsPureCall(IMethodSymbol? called, IMethodSymbol apply) =>
        (called is { MethodKind: MethodKind.LocalFunction } &&
         SymbolEqualityComparer.Default.Equals(called.ContainingSymbol, apply)) ||
        (called?.ReducedFrom is { Name: "Contains" } contains &&
         contains.ContainingType.ToDisplayString() == "System.Linq.Enumerable");

    [Fact]
    public void ProductionHoldAndSqlWritesBelongToTheTransitionFile()
    {
        var root = VerifiedRepositoryRoot.Find();
        Assert.True(File.Exists(Path.Combine(root, Owner)));
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (path == Owner || path.Split('/').Any(part => part is "obj" or "bin")) continue;
            var source = File.ReadAllText(file);
            if (SqlWrite.IsMatch(source) || HasHoldWrite(source))
            {
                violations.Add(path);
            }
        }
        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("INSERT OR IGNORE INTO merge_train_receipts VALUES(...)")]
    [InlineData("WITH stage AS (SELECT 1) UPDATE main.[merge_train_landings] SET state='finalized'")]
    [InlineData("UPDATE `main`.`merge_train_landings` SET state='finalized'")]
    [InlineData("REPLACE INTO \"merge_train_receipt_members\" VALUES(...)")]
    [InlineData("DELETE FROM [merge_train_receipts] WHERE train_id=$train")]
    public void OwnershipScanRecognizesSqlWriteForms(string sql) => Assert.Matches(SqlWrite, sql);

    [Theory]
    [InlineData("_receiptHoldStates.Clear();", true)]
    [InlineData("var alias = _receiptHoldStates; alias.Clear();", true)]
    [InlineData("var first = this._receiptHoldStates; var second = first; second[0] = 1;", true)]
    [InlineData("var alias = this._receiptHoldStates; _ = alias.Count;", false)]
    public void OwnershipScanFollowsLocalHoldCollectionAliases(string operation, bool writes)
    {
        var source = $$"""
            class Tracker
            {
                Dictionary<int, int> _receiptHoldStates = new();
                void Observe() { {{operation}} }
            }
            """;
        Assert.Equal(writes, HasHoldWrite(source));
    }

    private static bool HasHoldWrite(string source)
    {
        var collections = new HashSet<string>(HoldCollections, StringComparer.Ordinal);
        if (source.Contains("class PassedMergeTrainReceiptHolds", StringComparison.Ordinal))
            collections.UnionWith(["_observed", "_released"]);
        if (!collections.Any(name => source.Contains(name, StringComparison.Ordinal)))
            return false;

        var nodes = CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().ToArray();
        var assignments = nodes.OfType<AssignmentExpressionSyntax>().ToArray();
        var bindings = nodes.OfType<VariableDeclaratorSyntax>()
            .Where(variable => variable.Parent?.Parent is LocalDeclarationStatementSyntax)
            .Select(variable => (Name: variable.Identifier.ValueText, Value: variable.Initializer?.Value))
            .Concat(assignments.Where(assignment => assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                                                   assignment.Left is IdentifierNameSyntax)
                .Select(assignment => (Name: ((IdentifierNameSyntax)assignment.Left).Identifier.ValueText,
                    Value: (ExpressionSyntax?)assignment.Right)))
            .ToArray();
        var aliases = new HashSet<string>(collections, StringComparer.Ordinal);
        int previousCount;
        do
        {
            previousCount = aliases.Count;
            foreach (var (name, value) in bindings)
            {
                if (aliases.Contains(CollectionName(value)))
                    aliases.Add(name);
            }
        }
        while (aliases.Count != previousCount);

        return assignments.Any(assignment => WritesHold(assignment.Left, collections, aliases)) ||
            nodes.OfType<PrefixUnaryExpressionSyntax>().Any(expression =>
                (expression.IsKind(SyntaxKind.PreIncrementExpression) || expression.IsKind(SyntaxKind.PreDecrementExpression)) &&
                WritesHold(expression.Operand, collections, aliases)) ||
            nodes.OfType<PostfixUnaryExpressionSyntax>().Any(expression =>
                (expression.IsKind(SyntaxKind.PostIncrementExpression) || expression.IsKind(SyntaxKind.PostDecrementExpression)) &&
                WritesHold(expression.Operand, collections, aliases)) ||
            nodes.OfType<InvocationExpressionSyntax>().Any(call => CallsHoldMutator(call, aliases));
    }

    private static bool WritesHold(ExpressionSyntax target, HashSet<string> collections, HashSet<string> aliases) =>
        target is ElementAccessExpressionSyntax element
            ? aliases.Contains(CollectionName(element.Expression))
            : collections.Contains(CollectionName(target));

    private static bool CallsHoldMutator(InvocationExpressionSyntax call, HashSet<string> aliases)
    {
        var (name, receiver) = call.Expression switch
        {
            MemberAccessExpressionSyntax access => (access.Name.Identifier.ValueText, access.Expression),
            MemberBindingExpressionSyntax access => (access.Name.Identifier.ValueText,
                call.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression),
            _ => ("", null)
        };
        return aliases.Contains(CollectionName(receiver)) &&
            name is "Add" or "TryAdd" or "Remove" or "RemoveWhere" or "Clear" or "UnionWith" or "ExceptWith" or
                "IntersectWith" or "SymmetricExceptWith" or "TryUpdate" or "GetOrAdd" or "AddOrUpdate";
    }

    private static string CollectionName(ExpressionSyntax? expression) => expression switch
    {
        IdentifierNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        ParenthesizedExpressionSyntax parens => CollectionName(parens.Expression),
        CastExpressionSyntax cast => CollectionName(cast.Expression),
        _ => ""
    };
}
