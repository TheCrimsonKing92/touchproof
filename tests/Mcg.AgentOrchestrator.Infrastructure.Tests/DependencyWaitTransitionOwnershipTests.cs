using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class DependencyWaitTransitionOwnershipTests
{
    private const string Orchestration = "src/Mcg.AgentOrchestrator.App/Orchestration";
    private const string Owner = Orchestration + "/DependencyWaitTransitions.cs";
    private const string Executor = Orchestration + "/ConductorDependencyEdgeReconciler.cs";
    private const string Recorder = Orchestration + "/ConductorLandingBlockerRecorder.cs";
    private const string OwnerType = "Mcg.AgentOrchestrator.App.Orchestration.DependencyWaitTransitions";

    [Fact]
    public void Apply_IsStaticAndUsesOnlySuppliedTimeAndPureDependencies()
    {
        var root = VerifiedRepositoryRoot.Find();
        var tree = Read(root, Owner);
        var model = Bind([tree, Read(root, Recorder)]).GetSemanticModel(tree);
        Assert.Empty(model.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error));
        var apply = Assert.Single(tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>(),
            method => method.Identifier.ValueText == "Apply");
        Assert.True(apply.Modifiers.Any(SyntaxKind.StaticKeyword));
        Assert.Equal("DateTimeOffset now", apply.ParameterList.Parameters[2].ToString());

        var dependencies = apply.DescendantNodes().OfType<ExpressionSyntax>()
            .Where(node => node is InvocationExpressionSyntax or MemberAccessExpressionSyntax or BaseObjectCreationExpressionSyntax)
            .Select(node => (Node: node, Type: model.GetSymbolInfo(node).Symbol?.ContainingType))
            .Where(reference => reference.Type is { } type && !IsPure(type))
            .Select(reference => reference.Node.ToString()).ToArray();
        Assert.True(dependencies.Length == 0, string.Join(Environment.NewLine, dependencies));
    }

    [Fact]
    public void Orchestration_OnlyApplyEffectsWriteDependencyWaitsAndDropEdges()
    {
        var root = VerifiedRepositoryRoot.Find();
        string[] terms = ["DependencyWait", "ObserveLandingBlocker", "ClearLandingBlocker",
            "RemoveGoalDependency", "DEPENDENCY_EDGE_DROPPED", "dependency-wait"];
        var trees = Directory.EnumerateFiles(Path.Combine(root, Orchestration), "*.cs", SearchOption.AllDirectories)
            .Select(path => (Path: Path.GetRelativePath(root, path).Replace('\\', '/'), Source: File.ReadAllText(path)))
            .Where(file => terms.Any(term => file.Source.Contains(term, StringComparison.Ordinal)))
            .Select(file => CSharpSyntaxTree.ParseText(file.Source, path: file.Path)).ToArray();
        Assert.Contains(trees, tree => tree.FilePath == Owner);
        Assert.Contains(trees, tree => tree.FilePath == Executor);
        Assert.Contains(trees, tree => tree.FilePath == Recorder);
        var compilation = Bind(trees);
        var violations = trees.SelectMany(tree => Scan(compilation.GetSemanticModel(tree))).ToArray();
        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("""goal.ObserveLandingBlocker(new("dependency:id/dependency-wait", "wait", "id", default, "conductor", "next-tick"));""", "blocker write")]
    [InlineData("goal.ClearLandingBlocker();", "blocker clear")]
    [InlineData("kernel.RemoveGoalDependency(goal.Id, goal.Id);", "edge removal")]
    [InlineData("""kernel.RecordGoalPolicyDecision(goal.Id, $"DEPENDENCY_EDGE_DROPPED dependent={goal.Id}");""", "drop audit")]
    [InlineData("var effect = new DependencyWaitTransitions.Effect.ClearWait(null!);", "transition record")]
    public void Scan_DirectWritesAreReported(string operation, string violation)
    {
        const string path = Orchestration + "/NegativeControl.cs";
        var tree = CSharpSyntaxTree.ParseText($$"""
            using Mcg.AgentOrchestrator.Core;
            using Mcg.AgentOrchestrator.App.Orchestration;
            class NegativeControl
            {
                void Execute(Goal goal, AgentOrchestratorKernel kernel)
                {
                    {{operation}}
                }
            }
            """, path: path);
        var model = Bind([tree, Read(VerifiedRepositoryRoot.Find(), Owner)]).GetSemanticModel(tree);
        Assert.Contains(Scan(model), finding => finding.StartsWith(path, StringComparison.Ordinal) &&
            finding.Contains(violation, StringComparison.Ordinal));
    }

    private static SyntaxTree Read(string root, string path) =>
        CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, path)), path: path);

    private static CSharpCompilation Bind(SyntaxTree[] trees)
    {
        var globals = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.Linq;
            """);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Concat([typeof(DependencyWaitTransitions).Assembly.Location, typeof(Goal).Assembly.Location])
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create(typeof(DependencyWaitTransitionOwnershipTests).Assembly.GetName().Name!,
            [globals, .. trees], references);
    }

    private static bool IsPure(INamedTypeSymbol type) =>
        IsTransitionType(type) || type.ContainingNamespace.ToDisplayString() == "System.Collections.Immutable" ||
        type.SpecialType == SpecialType.System_String ||
        type.ToDisplayString() is "System.TimeSpan" or "System.ArgumentOutOfRangeException" or
            "System.Collections.Generic.CollectionExtensions" or "Mcg.AgentOrchestrator.Core.GoalId";

    private static bool IsTransitionType(INamedTypeSymbol type) =>
        type.ToDisplayString() == OwnerType || type.ContainingType is { } outer && IsTransitionType(outer);

    private static IEnumerable<string> Scan(SemanticModel model)
    {
        var path = model.SyntaxTree.FilePath;
        foreach (var node in model.SyntaxTree.GetRoot().DescendantNodes())
        {
            var method = node.FirstAncestorOrSelf<MethodDeclarationSyntax>();
            var name = method?.Identifier.ValueText;
            var inExecutor = path == Executor && name == "Evaluate";
            var inGenericRecorder = path == Recorder && name == "Observe" && ProtectsExistingWait(method!);

            string? issue = null;
            if (node is InvocationExpressionSyntax call)
            {
                issue = MethodName(call.Expression) switch
                {
                    "RemoveGoalDependency" when !inExecutor => "edge removal",
                    "ObserveDependencyWait" or "ClearDependencyWait" when !inExecutor => "effect bypass",
                    "ObserveLandingBlocker" when !(path == Recorder && name == "ObserveDependencyWait") &&
                        !(inGenericRecorder && WritesOtherKind(model, call)) => "blocker write",
                    "ClearLandingBlocker" when !(path == Recorder && name == "ClearDependencyWait") &&
                        !inGenericRecorder => "blocker clear",
                    _ => null
                };
            }
            else if (!inExecutor && node is LiteralExpressionSyntax or InterpolatedStringTextSyntax &&
                node.ToString().Contains("DEPENDENCY_EDGE_DROPPED", StringComparison.Ordinal))
            {
                issue = "drop audit";
            }
            else if (node is ExpressionSyntax expression && expression is BaseObjectCreationExpressionSyntax or WithExpressionSyntax &&
                model.GetTypeInfo(expression).Type is INamedTypeSymbol type && IsTransitionType(type) &&
                (type.Name is "Wait" or "State" or "Decision" || type.ContainingType?.Name == "Effect") &&
                !(path == Owner && (name == "Apply" || name == "FromPersisted" ||
                    node.FirstAncestorOrSelf<PropertyDeclarationSyntax>()?.Identifier.ValueText == "Absent")))
            {
                issue = "transition record";
            }

            if (issue is not null)
                yield return $"{path}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {issue}";
        }
    }

    private static string? MethodName(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax member => member.Name.Identifier.ValueText,
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        _ => null
    };

    private static bool ProtectsExistingWait(MethodDeclarationSyntax method) =>
        method.DescendantNodes().OfType<TryStatementSyntax>().FirstOrDefault()?.Block.Statements
            .Skip(1).FirstOrDefault() is IfStatementSyntax { Statement: ReturnStatementSyntax } guard &&
        guard.Condition.ToString() == "current.LandingBlocker is { } blocker && IsDependencyWaitKind(blocker.Kind)";

    private static bool WritesOtherKind(SemanticModel model, InvocationExpressionSyntax call)
    {
        if (call.ArgumentList.Arguments.Single().Expression is not BaseObjectCreationExpressionSyntax
            { ArgumentList.Arguments: [{ Expression: var kind }, ..] })
            return false;

        if (model.GetConstantValue(kind) is { HasValue: true, Value: string constant })
            return !ConductorLandingBlockerRecorder.IsDependencyWaitKind(constant);

        return kind is IdentifierNameSyntax { Identifier.ValueText: "kind" } &&
            call.FirstAncestorOrSelf<StatementSyntax>() is { Parent: BlockSyntax block } statement &&
            block.Statements.TakeWhile(item => item != statement).OfType<IfStatementSyntax>().Any(
                guard => guard is { Statement: ReturnStatementSyntax } &&
                    guard.Condition.ToString() == "IsDependencyWaitKind(kind)");
    }
}
