using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Mcg.TestAnalyzers;

/// <summary>
/// Reports wall-clock values that contribute to an xUnit Assert argument other than its failure
/// message, and explicit throws controlled by a timing-derived if or conditional expression.
/// Provenance follows local values and lexically declared lambdas within a method. Custom
/// assertion APIs, arbitrary calls, fields and values from other assemblies are outside this analysis.
/// A constant Thread.Sleep or consumed constant Task.Delay is reported when control flow can
/// reach an assertion afterward in the same execution.
/// A timed boolean wait is hang-only when on completion its result is passed directly or through
/// locals to Assert.True with a literal or interpolated message containing at least three words
/// after normalization and excluding generic timeout phrases. A timed non-boolean signal await
/// may throw on timeout and requires no message.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class WallClockAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "MCG0001";
    public const string MemberProperty = "Member";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Test decides on wall-clock time",
        "Test decides on wall-clock time ({0})",
        "Reliability",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly SymbolDisplayFormat BaselineMemberFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType |
                       SymbolDisplayMemberOptions.IncludeParameters |
                       SymbolDisplayMemberOptions.IncludeExplicitInterface,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType |
                          SymbolDisplayParameterOptions.IncludeParamsRefOut);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!WallClockSymbols.TryResolve(start.Compilation, out var symbols, out _))
                return;

            start.RegisterOperationBlockAction(block =>
            {
                if (block.OwningSymbol is not IMethodSymbol
                    { MethodKind: not (MethodKind.LocalFunction or MethodKind.AnonymousFunction) } method)
                    return;

                var member = method.ToDisplayString(BaselineMemberFormat);
                foreach (var operation in block.OperationBlocks)
                {
                    // Every supported source or wait spells one of these identifiers even with an alias
                    // or a using-static directive. Skip CFG construction for other method bodies.
                    if (!operation.Syntax.DescendantTokens().Any(token =>
                            token.IsKind(SyntaxKind.IdentifierToken) &&
                            WallClockSymbols.SourceNames.Contains(token.ValueText)))
                        continue;

                    var properties = ImmutableDictionary<string, string?>.Empty.Add(MemberProperty, member);
                    var flow = new WallClockFlow(symbols!, block.CancellationToken);
                    flow.Analyze(block.GetControlFlowGraph(operation));
                    foreach (var finding in flow.Findings)
                    {
                        block.ReportDiagnostic(Diagnostic.Create(
                            Rule, finding.Key.GetLocation(), properties, finding.Value));
                    }
                }
            });
        });
    }

    internal static string? MissingRequiredType(Compilation compilation) =>
        WallClockSymbols.TryResolve(compilation, out _, out var missing) ? null : missing;
}
