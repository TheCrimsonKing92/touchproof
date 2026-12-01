using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: scans read-only source and binds it in an isolated Roslyn compilation.
public sealed class PendingLandingHoldTransitionOwnershipTests
{
    private const string Orchestration = "src/Mcg.AgentOrchestrator.App/Orchestration";
    private const string Owner = Orchestration + "/PendingLandingHoldTransitions.cs";
    private const string Tracker = "PendingMergeTrainLandingHolds";
    private const string OwnerType = "Mcg.AgentOrchestrator.App.Orchestration.PendingLandingHoldTransitions";

    [Fact]
    public void Apply_IsStaticAndUsesOnlySuppliedTimeAndPureDependencies()
    {
        var file = Path.Combine(VerifiedRepositoryRoot.Find(), Owner);
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: Owner);
        var model = Bind([tree]).GetSemanticModel(tree);
        Assert.Empty(model.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var owner = Assert.Single(tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>());
        Assert.Equal(nameof(PendingLandingHoldTransitions), owner.Identifier.ValueText);
        var apply = Assert.Single(owner.Members.OfType<MethodDeclarationSyntax>(), method => method.Identifier.ValueText == "Apply");
        Assert.True(apply.Modifiers.Any(SyntaxKind.StaticKeyword));
        Assert.Equal("DateTimeOffset now", apply.ParameterList.Parameters[2].ToString());

        var dependencies = tree.GetRoot().DescendantNodes().OfType<ExpressionSyntax>().Where(node =>
                node is InvocationExpressionSyntax or MemberAccessExpressionSyntax or BaseObjectCreationExpressionSyntax)
            .Select(node => (Node: node, Type: model.GetSymbolInfo(node).Symbol?.ContainingType))
            .Where(reference => reference.Type is { } type && !IsPureDependency(type))
            .Select(reference => reference.Node.ToString()).ToArray();
        Assert.True(dependencies.Length == 0, string.Join(Environment.NewLine, dependencies));
    }

    [Fact]
    public void Orchestration_OnlyApplyWritesPendingLandingStateAndDisposition()
    {
        var root = VerifiedRepositoryRoot.Find();
        var trees = Directory.EnumerateFiles(Path.Combine(root, Orchestration), "*.cs", SearchOption.AllDirectories)
            .Select(path => (Path: Path.GetRelativePath(root, path).Replace('\\', '/'), Source: File.ReadAllText(path)))
            .Where(file => file.Source.Contains(nameof(PendingLandingHoldTransitions), StringComparison.Ordinal) ||
                           file.Source.Contains(Tracker, StringComparison.Ordinal) ||
                           file.Source.Contains("PendingLandings", StringComparison.Ordinal) ||
                           file.Source.Contains(nameof(PendingLandingAdmissionHold), StringComparison.Ordinal))
            .Select(file => CSharpSyntaxTree.ParseText(file.Source, path: file.Path)).ToArray();
        Assert.Contains(trees, tree => tree.FilePath == Owner);
        Assert.Contains(trees, tree => tree.FilePath == $"{Orchestration}/{Tracker}.cs");
        Assert.Contains(trees, tree => tree.FilePath == $"{Orchestration}/PassedMergeTrainReceiptAdmission.cs");

        var compilation = Bind(trees);
        var violations = trees.SelectMany(tree => Scan(compilation.GetSemanticModel(tree))).ToArray();
        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("_state = _state with { Pass = 0 };", "snapshot")]
    [InlineData("_state = PendingLandingHoldTransitions.State.Absent;", "snapshot")]
    [InlineData("(_state, _) = (PendingLandingHoldTransitions.State.Absent, 0);", "snapshot")]
    [InlineData("PendingLandingHoldTransitions.State copy = new(null!, null!, null!, null!, 0, false);", "transition record")]
    [InlineData("var a = _held; var b = a; b.Clear();", "hold collection")]
    [InlineData("var a = _held; a[0] = 1;", "hold collection")]
    [InlineData("var a = _held; (_, (a[0], _)) = (0, (1, 2));", "hold collection")]
    [InlineData("var r = _state.Reservations.Values.First(); _ = r with { Disposition = 0 };", "transition record")]
    [InlineData("foreach (var d in PendingLandingAdmissionHold.Evaluate([], [], [], null!)) results[d.GoalId.Value] = 1;",
        "reservation proposal")]
    public void Scan_DirectWritesAndProposalBypass_AreReported(string operation, string violation)
    {
        const string path = Orchestration + "/NegativeControl.cs";
        var tree = CSharpSyntaxTree.ParseText($$"""
            using Mcg.AgentOrchestrator.App.Orchestration;
            class PendingMergeTrainLandingHolds
            {
                private PendingLandingHoldTransitions.State _state = null!;
                private Dictionary<int, int> _held = new();
                void Execute()
                {
                    var results = new Dictionary<string, int>();
                    {{operation}}
                }
            }
            """, path: path);
        Assert.Contains(Scan(Bind([tree]).GetSemanticModel(tree)),
            finding => finding.StartsWith(path, StringComparison.Ordinal) && finding.Contains(violation, StringComparison.Ordinal));
    }

    private static CSharpCompilation Bind(SyntaxTree[] trees)
    {
        var globals = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.Linq;
            """);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Concat([typeof(PendingLandingHoldTransitions).Assembly.Location, typeof(MergeTrainReceipt).Assembly.Location])
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create(typeof(PendingLandingHoldTransitionOwnershipTests).Assembly.GetName().Name!,
            [globals, .. trees], references);
    }

    private static bool IsPureDependency(INamedTypeSymbol type) =>
        IsOwnerType(type) || type.ContainingNamespace.ToDisplayString() == "System.Collections.Immutable" ||
        type.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.KeyValuePair<TKey, TValue>" ||
        type.ToDisplayString() is "System.Linq.Enumerable" or "System.StringComparer" or "System.StringComparison" or
            "System.TimeSpan" or "System.ArgumentOutOfRangeException" or
            "Mcg.AgentOrchestrator.Core.MergeTrainReceipt" or "Mcg.AgentOrchestrator.Core.MergeTrainIdentity" or
            "Mcg.AgentOrchestrator.Core.MergeTrainGateOutcome" or
            "Mcg.AgentOrchestrator.App.Orchestration.PendingLandingAdmissionHold.Decision";

    private static IEnumerable<string> Scan(SemanticModel model)
    {
        var nodes = model.SyntaxTree.GetRoot().DescendantNodes().ToArray();
        var assignments = nodes.OfType<AssignmentExpressionSyntax>().ToArray();
        var aliases = new HashSet<string>(StringComparer.Ordinal) { "_held", "_observed", "_expired", "_exhausted", "_reservations" };
        var bindings = nodes.OfType<VariableDeclaratorSyntax>()
            .Where(variable => variable.Parent?.Parent is LocalDeclarationStatementSyntax)
            .Select(variable => (variable.Identifier.ValueText, variable.Initializer?.Value))
            .Concat(assignments.Where(write => write.Left is IdentifierNameSyntax)
                .Select(write => (((IdentifierNameSyntax)write.Left).Identifier.ValueText, (ExpressionSyntax?)write.Right)))
            .ToArray();
        int count;
        do
        {
            count = aliases.Count;
            foreach (var (alias, value) in bindings)
            {
                if (IsProtectedCollection(value)) aliases.Add(alias);
            }
        }
        while (count != aliases.Count);

        bool IsProtectedCollection(ExpressionSyntax? expression) => expression switch
        {
            ParenthesizedExpressionSyntax parenthesized => IsProtectedCollection(parenthesized.Expression),
            CastExpressionSyntax cast => IsProtectedCollection(cast.Expression),
            null => false,
            _ => aliases.Contains(Name(expression)) ||
                 (model.GetSymbolInfo(expression).Symbol is IPropertySymbol property &&
                  IsOwnerType(property.ContainingType) && property.ContainingType.Name == "State" &&
                  property.Name is "Held" or "Observed" or "Terminal" or "Reservations")
        };

        foreach (var node in nodes)
        {
            if (model.SyntaxTree.FilePath == Owner &&
                (node.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.Identifier.ValueText == "Apply" ||
                 node.FirstAncestorOrSelf<PropertyDeclarationSyntax>()?.Identifier.ValueText == "Absent"))
                continue;

            var violation = node switch
            {
                BaseObjectCreationExpressionSyntax creation when IsTransitionRecord(model.GetTypeInfo(creation).Type)
                    => "constructs a transition record",
                WithExpressionSyntax copy when IsTransitionRecord(model.GetTypeInfo(copy.Expression).Type)
                    => "copies a transition record",
                FieldDeclarationSyntax field when field.Declaration.Variables.Any(variable =>
                    variable.Identifier.ValueText == "_state") &&
                    IsTransitionRecord(model.GetTypeInfo(field.Declaration.Type).Type) &&
                    (!field.Modifiers.Any(SyntaxKind.PrivateKeyword) ||
                     !field.Declaration.Variables.All(variable => ReadsApplyState(model, variable.Initializer?.Value)))
                    => "initializes or exposes the hold snapshot",
                AssignmentExpressionSyntax write when AssignmentTargets(write.Left).Any(target =>
                    Name(target) == "_state" && IsTransitionRecord(model.GetTypeInfo(target).Type)) &&
                    !ReadsApplyState(model, write.Right)
                    => "replaces the hold snapshot",
                AssignmentExpressionSyntax write when AssignmentTargets(write.Left).Any(target =>
                    IsProtectedCollection(target) ||
                    target is ElementAccessExpressionSyntax element && IsProtectedCollection(element.Expression))
                    => "writes a hold collection",
                RefExpressionSyntax reference when Name(reference.Expression) == "_state" ||
                    IsProtectedCollection(reference.Expression)
                    => "aliases the hold snapshot or a collection by reference",
                ArgumentSyntax argument when argument.RefKindKeyword.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword &&
                    (Name(argument.Expression) == "_state" || IsProtectedCollection(argument.Expression))
                    => "passes the hold snapshot or a collection by writable reference",
                InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access }
                    when IsProtectedCollection(access.Expression) && access.Name.Identifier.ValueText is
                        "Add" or "TryAdd" or "Remove" or "Clear" or "RemoveWhere" or "UnionWith" or "ExceptWith"
                    => "mutates a hold collection",
                InvocationExpressionSyntax evaluation when model.GetSymbolInfo(evaluation).Symbol is IMethodSymbol
                    { Name: "Evaluate", ContainingType.Name: nameof(PendingLandingAdmissionHold) } &&
                    (evaluation.Parent?.Parent?.Parent is not InvocationExpressionSyntax consumer ||
                     model.GetSymbolInfo(consumer).Symbol is not IMethodSymbol
                        { Name: "ConsumeReservations", ContainingType.Name: Tracker })
                    => "bypasses the reservation proposal boundary",
                _ => null
            };
            if (violation is not null)
                yield return $"{model.SyntaxTree.FilePath}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {violation}";
        }
    }

    private static IEnumerable<ExpressionSyntax> AssignmentTargets(ExpressionSyntax target) => target switch
    {
        TupleExpressionSyntax tuple => tuple.Arguments.SelectMany(argument => AssignmentTargets(argument.Expression)),
        ParenthesizedExpressionSyntax parenthesized => AssignmentTargets(parenthesized.Expression),
        _ => [target]
    };

    private static bool ReadsApplyState(SemanticModel model, ExpressionSyntax? expression)
    {
        if (expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "State" } access)
            return false;
        var source = access.Expression;
        if (model.GetSymbolInfo(source).Symbol is ILocalSymbol local)
            source = (local.DeclaringSyntaxReferences.Single().GetSyntax() as VariableDeclaratorSyntax)?.Initializer?.Value;
        return source is InvocationExpressionSyntax call && model.GetSymbolInfo(call).Symbol is IMethodSymbol method &&
            method.Name == "Apply" && IsOwnerType(method.ContainingType);
    }

    private static bool IsTransitionRecord(ITypeSymbol? type) => type is INamedTypeSymbol named &&
        IsOwnerType(named) && named.Name is "State" or "Hold" or "Reservation" or "Decision";

    private static bool IsOwnerType(INamedTypeSymbol type) =>
        type.ToDisplayString() == OwnerType || type.ContainingType?.ToDisplayString() == OwnerType;

    private static string Name(ExpressionSyntax? expression) => expression switch
    {
        IdentifierNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        ParenthesizedExpressionSyntax parenthesized => Name(parenthesized.Expression),
        CastExpressionSyntax cast => Name(cast.Expression),
        _ => ""
    };
}
