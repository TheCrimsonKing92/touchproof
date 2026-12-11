using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

[LiveTreeStructural]
public sealed class ConductorTickStepCoverageSourceTests
{
    private static readonly HashSet<string> CallbackExceptions = new(StringComparer.Ordinal)
    {
        "intentGoalReloadObservations.Clear", "evictedGoalStatuses.Clear",
        "Select", "ToArray", "ToHashSet", "Concat", "Distinct",
        "CliPersistentStateRunner.IsParkedGoalSafetyNetSweepTick"
    };

    private static readonly HashSet<string> SweepClockExceptions = new(StringComparer.Ordinal)
    {
        "_stepLedger.EnterPhase", "ReadProcessCpu", "ThrowIfFaulted",
        "ConductorRelaunchDrainIntentBoundary.RunsAfterDrainStep"
    };

    [Fact]
    public void SweepRegions_MeasureEveryNontrivialInvocation()
    {
        var callback = ReadCallback();
        Assert.Empty(FindUnwrapped(callback.Statements, CallbackExceptions));
        var (sweep, start, stop) = ReadSweepClock();
        Assert.Empty(FindUnwrapped(sweep.Statements.Skip(start + 1).Take(stop - start - 1), SweepClockExceptions));
    }

    [Fact]
    public void SweepRegions_RejectAnInsertedUnwrappedCall()
    {
        var callback = ReadCallback();
        var amendedCallback = callback.WithStatements(callback.Statements.Insert(0,
            SyntaxFactory.ParseStatement("loopKernel.Goals.First().ToString();")));
        Assert.Contains("loopKernel.Goals.First().ToString", FindUnwrapped(amendedCallback.Statements, CallbackExceptions));

        var (sweep, start, stop) = ReadSweepClock();
        var amendedSweep = sweep.WithStatements(sweep.Statements.Insert(start + 1,
            SyntaxFactory.ParseStatement("kernel.Goals.First().ToString();")));
        Assert.Contains("kernel.Goals.First().ToString",
            FindUnwrapped(amendedSweep.Statements.Skip(start + 1).Take(stop - start), SweepClockExceptions));
    }

    private static BlockSyntax ReadCallback()
    {
        var root = ReadSource("Cli", "CliCommandHandlers.Goals.cs");
        var callback = Assert.Single(root.DescendantNodes().OfType<LocalFunctionStatementSyntax>(), function =>
            function.Identifier.ValueText == "reconcileSweep" && function.Body?.Statements.LastOrDefault() is
                ReturnStatementSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "terminalSweep" } });
        return Assert.IsType<BlockSyntax>(callback.Body);
    }

    private static (BlockSyntax Block, int Start, int Stop) ReadSweepClock()
    {
        var root = ReadSource("Orchestration", "ConductorBatchLoop.cs");
        var start = Assert.Single(root.DescendantNodes().OfType<LocalDeclarationStatementSyntax>(), statement =>
            statement.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "sweepClock"));
        var block = Assert.IsType<BlockSyntax>(start.Parent);
        var stop = Assert.Single(block.Statements.OfType<ExpressionStatementSyntax>(), statement =>
            statement.Expression is InvocationExpressionSyntax invocation && Target(invocation) == "sweepClock.Stop");
        return (block, block.Statements.IndexOf(start), block.Statements.IndexOf(stop));
    }

    private static SyntaxNode ReadSource(string directory, string fileName)
    {
        var path = Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(), "src", "Mcg.AgentOrchestrator.App", directory, fileName);
        return CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
    }

    private static IEnumerable<string> FindUnwrapped(IEnumerable<StatementSyntax> statements, HashSet<string> exceptions)
    {
        foreach (var invocation in statements.SelectMany(statement => statement.DescendantNodes().OfType<InvocationExpressionSyntax>()))
        {
            if (IsTimingWrapper(invocation) || IsInsideTimingCallback(invocation)) continue;
            var target = Target(invocation);
            var member = invocation.Expression is MemberAccessExpressionSyntax access ? access.Name.Identifier.ValueText : target;
            if (!exceptions.Contains(target) && !exceptions.Contains(member)) yield return target;
        }
    }

    private static bool IsInsideTimingCallback(InvocationExpressionSyntax invocation) =>
        invocation.Ancestors().OfType<AnonymousFunctionExpressionSyntax>().Any(callback =>
            callback.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax wrapper } } &&
            IsTimingWrapper(wrapper));

    private static bool IsTimingWrapper(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "ConductorTickStepLedger" },
            Name.Identifier.ValueText: "Measure" } => true,
        SimpleNameSyntax { Identifier.ValueText: "RunJanitorialPhase" } => true,
        _ => false
    };

    private static string Target(InvocationExpressionSyntax invocation) => invocation.Expression is MemberBindingExpressionSyntax binding
        ? binding.Name.Identifier.ValueText
        : string.Concat(invocation.Expression.DescendantTokens().Select(token => token.Text));
}
