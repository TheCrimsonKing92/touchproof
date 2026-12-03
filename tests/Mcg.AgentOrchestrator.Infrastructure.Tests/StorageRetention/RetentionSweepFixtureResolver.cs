using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal sealed class RetentionSweepFixtureResolver(
    IEnumerable<SyntaxTree> trees,
    Func<InvocationExpressionSyntax, bool?> classifyDirectSweep)
{
    private readonly CSharpCompilation compilation = CSharpCompilation.Create("StorageRetentionFixtureBindings", trees,
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
    private readonly Dictionary<SyntaxTree, SemanticModel> models = new();
    private readonly Dictionary<INamedTypeSymbol, bool?> rootedByType = new(SymbolEqualityComparer.Default);

    // Null means the receiver has no evidence of a retention sweep.
    internal bool? Classify(InvocationExpressionSyntax call, ExpressionSyntax receiver, bool hasKnownFixtureDeclaration)
    {
        var model = Model(call.SyntaxTree);
        if (model.GetTypeInfo(receiver).Type is not INamedTypeSymbol { TypeKind: not TypeKind.Error } type)
            return hasKnownFixtureDeclaration ? false : null;

        // Resolve inherited Run at the call site so a hiding member does not classify as the base sweep.
        if (model.GetSymbolInfo(call).Symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary } method &&
            !SymbolEqualityComparer.Default.Equals(method.ContainingType, type))
            return ClassifyRunMethods([method]);

        if (rootedByType.TryGetValue(type, out var rooted))
            return rooted;

        rooted = ClassifyRunMethods(type.GetMembers("Run").OfType<IMethodSymbol>());
        if (rooted is null && type.Name == nameof(RetentionReclaimFixture) &&
            type.ContainingType is null && type.ContainingNamespace.IsGlobalNamespace)
            rooted = false;

        rootedByType.Add(type, rooted);
        return rooted;
    }

    private bool? ClassifyRunMethods(IEnumerable<IMethodSymbol> runMethods)
    {
        var pending = new Stack<IMethodSymbol>(runMethods);
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var foundRootedSweep = false;
        while (pending.TryPop(out var method))
        {
            if (!visited.Add(method.OriginalDefinition))
                continue;

            foreach (var declaration in method.OriginalDefinition.DeclaringSyntaxReferences)
            {
                foreach (var call in declaration.GetSyntax().DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    switch (classifyDirectSweep(call))
                    {
                        case false:
                            return false;
                        case true:
                            foundRootedSweep = true;
                            break;
                        case null:
                            if (Model(call.SyntaxTree).GetSymbolInfo(call).Symbol is IMethodSymbol target)
                                pending.Push(target);
                            break;
                    }
                }
            }
        }

        return foundRootedSweep ? true : null;
    }

    private SemanticModel Model(SyntaxTree tree)
    {
        if (!models.TryGetValue(tree, out var model))
        {
            model = compilation.GetSemanticModel(tree);
            models.Add(tree, model);
        }

        return model;
    }
}
