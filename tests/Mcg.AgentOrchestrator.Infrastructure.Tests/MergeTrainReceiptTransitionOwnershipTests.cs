using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public sealed class MergeTrainReceiptTransitionOwnershipTests
{
    private const string Owner = "src/Mcg.AgentOrchestrator.Execution/Persistence/MergeTrainReceiptTransitions.cs";
    private const string SqlComment = """/\*[\s\S]*?(?:\*/|\z)|--[^\n]*""";
    private const string SqlTrivia = $$"""(?:\s|(?>{{SqlComment}}))""";
    private const string SqlQuotedToken = """(?:"(?:[^"]|"")*"|\[[^\]]*\]|`(?:[^`]|``)*`|'(?:[^']|'')*')""";
    private const string SqlOwnedTable =
        """merge_train_(?:receipts|landings|receipt_members|pair_suppressions|implicated_candidates|guard_renewals)""";

    // Consume whole comments and quoted tokens before looking for writes at the next position.
    private static readonly Regex SqlTokenOrWrite = new(
        $$"""
        {{SqlComment}} | {{SqlQuotedToken}} |
        (?<write>
            (?<![\w$])
            (?:
                INSERT (?:{{SqlTrivia}}+OR{{SqlTrivia}}+\w+)? {{SqlTrivia}}+ INTO |
                (?:REPLACE|MERGE) {{SqlTrivia}}+ INTO |
                UPDATE (?:{{SqlTrivia}}+OR{{SqlTrivia}}+\w+)? |
                DELETE {{SqlTrivia}}+ FROM
            )
            (?![\w$]) {{SqlTrivia}}*
            (?:(?:[\w$]+|{{SqlQuotedToken}}) {{SqlTrivia}}* \. {{SqlTrivia}}*)?
            (?:{{SqlOwnedTable}}(?![\w$])|"{{SqlOwnedTable}}"|\[{{SqlOwnedTable}}\]|`{{SqlOwnedTable}}`|'{{SqlOwnedTable}}')
            (?!{{SqlTrivia}}*\.)
        )
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);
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

    [Theory]
    [InlineData("internal record Decision { internal bool Exists { get; } = System.IO.File.Exists(\"receipt.db\"); }",
        "return new();", "new()")]
    [InlineData("internal record Decision { internal Decision() { _ = System.IO.File.Exists(\"receipt.db\"); } }",
        "return new();", "new()")]
    [InlineData("""
        internal record BaseDecision { internal bool Exists { get; } = System.IO.File.Exists("receipt.db"); }
        internal record Decision : BaseDecision;
        """, "return new();", "new()")]
    [InlineData("""
        internal sealed record Decision()
        {
            private Decision(Decision original) { _ = System.IO.File.Exists("receipt.db"); }
        }
        """, "return current with { };", "current with { }")]
    [InlineData("""
        internal record Decision();
        internal sealed record DerivedDecision() : Decision
        {
            private DerivedDecision(DerivedDecision original) : base(original)
            {
                _ = System.IO.File.Exists("receipt.db");
            }
        }
        """, "return current with { };", "current with { }")]
    public void PurityScanRejectsRecordConstructionWithUserCode(string records, string body, string dependency)
    {
        var (model, apply) = BindApply($$"""
            internal class MergeTrainReceiptTransitions
            {
                {{records}}
                internal static Decision Apply(Decision current, DateTimeOffset now) { {{body}} }
            }
            """);
        Assert.Empty(model.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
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
                    !HasPureRecordConstruction(model.GetTypeInfo(creation).Type, method.ContainingType):
                    yield return creation.ToString();
                    break;
                case WithExpressionSyntax copy when
                    !HasPureRecordCopy(model.GetTypeInfo(copy.Expression).Type, method.ContainingType):
                    yield return copy.ToString();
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

    // A record-class copy can dispatch to a derived type's copy constructor.
    private static bool HasPureRecordCopy(ITypeSymbol? type, INamedTypeSymbol owner) =>
        type is { IsSealed: true } && HasPureRecordConstruction(type, owner);

    private static bool HasPureRecordConstruction(ITypeSymbol? type, INamedTypeSymbol owner)
    {
        if (type is not INamedTypeSymbol record || !IsTransitionRecord(record, owner))
            return false;

        // Construction and copying can run declarations outside Apply even for target-typed new().
        return record.DeclaringSyntaxReferences.All(reference =>
                   reference.GetSyntax() is RecordDeclarationSyntax declaration &&
                   declaration.BaseList?.Types.Any(baseType => baseType is PrimaryConstructorBaseTypeSyntax) != true &&
                   !declaration.Members.Any(member => member switch
                   {
                       ConstructorDeclarationSyntax => true,
                       PropertyDeclarationSyntax property => property.Initializer is not null,
                       BaseFieldDeclarationSyntax field => field.Declaration.Variables.Any(variable => variable.Initializer is not null),
                       _ => false
                   })) &&
               (record.BaseType is { SpecialType: SpecialType.System_Object } ||
                HasPureRecordConstruction(record.BaseType, owner));
    }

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
            if (HasSqlWrite(source) || HasHoldWrite(source))
            {
                violations.Add(path);
            }
        }
        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("INSERT OR IGNORE INTO merge_train_receipts VALUES(...)", true)]
    [InlineData("WITH stage AS (SELECT 1) UPDATE main.[merge_train_landings] SET state='finalized'", true)]
    [InlineData("UPDATE /* record the disposition */ main.[merge_train_landings] SET state='finalized'", true)]
    [InlineData("UPDATE-- record the disposition\nmain/* schema */./* table */[merge_train_landings] SET state='finalized'", true)]
    [InlineData("INSERT/* conflict policy */OR IGNORE INTO/* table */merge_train_receipts VALUES(...)", true)]
    [InlineData("UPDATE `main`.`merge_train_landings` SET state='finalized'", true)]
    [InlineData("REPLACE INTO \"merge_train_receipt_members\" VALUES(...)", true)]
    [InlineData("DELETE FROM [merge_train_receipts] WHERE train_id=$train", true)]
    [InlineData("UPDATE[merge_train_landings] SET state='finalized'", true)]
    [InlineData("UPDATE OR IGNORE\"merge_train_landings\" SET state='finalized'", true)]
    [InlineData("-- UPDATE merge_train_landings SET state='finalized'", false)]
    [InlineData("/* UPDATE merge_train_landings SET state='finalized' */ SELECT * FROM merge_train_landings", false)]
    [InlineData("SELECT 'UPDATE merge_train_landings SET state=''finalized'''", false)]
    [InlineData("UPDATE [merge_train_landings_archive] SET state='finalized'", false)]
    [InlineData("-- comment\nUPDATE[merge_train_landings] SET state='finalized'", true)]
    public void OwnershipScanDistinguishesSqlWritesFromCommentsAndReads(string sql, bool writes)
    {
        var source = "const string Sql = \"\"\"\n" + sql + "\n\"\"\";";
        Assert.Equal(writes, HasSqlWrite(source));
    }

    [Fact]
    public void OwnershipScanIgnoresSqlInCSharpComments()
    {
        const string source = """// const string Sql = "UPDATE merge_train_landings SET state='finalized'";""";
        Assert.False(HasSqlWrite(source));
    }

    [Fact]
    public void OwnershipScanReadsSqlInInterpolatedStrings()
    {
        const string source = """var sql = $"UPDATE[merge_train_landings] SET state={state}";""";
        Assert.True(HasSqlWrite(source));
    }

    [Theory]
    [InlineData("\"UPDATE \" + Table + \" SET state='finalized'\"", true)]
    [InlineData("$\"UPDATE {Table} SET state='finalized'\"", true)]
    [InlineData("\"-- \" + \"UPDATE merge_train_landings SET state='finalized'\"", false)]
    public void OwnershipScanClassifiesAssembledConstantSql(string expression, bool writes)
    {
        var source = $$"""
            static class Writer
            {
                const string Table = "merge_train_landings";
                const string Sql = {{expression}};
            }
            """;
        Assert.Equal(writes, HasSqlWrite(source));
    }

    [Fact]
    public void OwnershipScanReadsSqlWithSplitTableName()
    {
        const string source = """
            const string Sql = "UPDATE " + ("merge_" + "train_landings") + " SET state='finalized'";
            """;
        Assert.True(HasSqlWrite(source));
    }

    private static bool HasSqlWrite(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var model = new Lazy<SemanticModel>(() => CSharpCompilation.Create("MergeTrainReceiptSqlOwnership", [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]).GetSemanticModel(tree));
        return Scan(tree.GetRoot());

        bool Scan(SyntaxNode node)
        {
            var constant = node switch
            {
                LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) =>
                    literal.Token.ValueText,
                BinaryExpressionSyntax addition when addition.IsKind(SyntaxKind.AddExpression) =>
                    model.Value.GetConstantValue(addition).Value as string,
                InterpolatedStringExpressionSyntax interpolated =>
                    model.Value.GetConstantValue(interpolated).Value as string,
                _ => null
            };

            // SQL comments and quotes can span fragments of a single constant expression.
            if (constant is not null)
                return MatchesWrite(constant);

            if (node is InterpolatedStringExpressionSyntax dynamicSql &&
                MatchesWrite(string.Concat(dynamicSql.Contents.Select(part =>
                    part is InterpolatedStringTextSyntax text ? text.TextToken.ValueText : "{}"))))
                return true;

            return node.ChildNodes().Any(Scan);
        }

        static bool MatchesWrite(string sql) =>
            sql.Contains("merge_train_", StringComparison.OrdinalIgnoreCase) &&
            SqlTokenOrWrite.Matches(sql).Any(match => match.Groups["write"].Success);
    }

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
