using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

[LiveTreeStructural]
public sealed class LaneMembershipTestLiteralGuardTests
{
    [Theory]
    [InlineData(nameof(AcceptanceLaneMembershipTests))]
    [InlineData(nameof(IsolatedProcessSpawningRemainderChainTests))]
    public void MembershipAssertionsDoNotEnumerateShippedClassesOrTimes(string owner)
    {
        var repository = InfrastructureTestSupport.FindRepositoryRoot();
        var path = Path.Combine(repository, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", owner + ".cs");
        var classes = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(AcceptanceGateEngineSettings.Load(repository), repository);
        var names = classes.SelectMany(item => new[] { item.FullName, item.FullName.Split('.', '+').Last() })
            .Where(name => name != owner).ToHashSet(StringComparer.Ordinal);
        var syntax = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        Assert.DoesNotContain(syntax.DescendantNodes().OfType<TypeOfExpressionSyntax>(),
            expression => names.Contains(expression.Type.ToString()));
        Assert.DoesNotContain(syntax.DescendantNodes().OfType<InvocationExpressionSyntax>(), expression =>
            expression.Expression.ToString() == "nameof" &&
            expression.ArgumentList.Arguments.Any(argument => names.Contains(argument.Expression.ToString())));
        Assert.DoesNotContain(syntax.DescendantNodes().OfType<LiteralExpressionSyntax>(),
            literal => names.Contains(literal.Token.ValueText) ||
                literal.IsKind(SyntaxKind.NumericLiteralExpression) &&
                literal.Ancestors().TakeWhile(node => node is not StatementSyntax).Any(node =>
                    node.DescendantTokens().Any(token => token.ValueText.EndsWith("Seconds", StringComparison.Ordinal))));
    }
}
