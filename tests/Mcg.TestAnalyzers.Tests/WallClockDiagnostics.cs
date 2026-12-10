using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Mcg.TestAnalyzers.Tests;

internal static class WallClockDiagnostics
{
    internal static async Task<IReadOnlyList<ClockOccurrence>> Collect(
        Compilation compilation,
        Func<string, string> repositoryPath,
        CancellationToken cancellationToken)
    {
        var missingType = WallClockAnalyzer.MissingRequiredType(compilation);
        if (missingType is not null)
            throw new InvalidDataException($"Required analyzer type '{missingType}' did not bind.");

        var options = new CompilationWithAnalyzersOptions(
            new AnalyzerOptions(ImmutableArray<AdditionalText>.Empty),
            onAnalyzerException: null, concurrentAnalysis: true, logAnalyzerExecutionTime: false,
            reportSuppressedDiagnostics: true);
        var analyzer = ImmutableArray.Create<DiagnosticAnalyzer>(new WallClockAnalyzer());
        var diagnostics = await compilation.WithAnalyzers(analyzer, options).GetAnalyzerDiagnosticsAsync(cancellationToken);
        return diagnostics.Select(diagnostic =>
        {
            if (diagnostic.Id != WallClockAnalyzer.DiagnosticId ||
                !diagnostic.Properties.TryGetValue(WallClockAnalyzer.MemberProperty, out var member) ||
                string.IsNullOrEmpty(member) || !diagnostic.Location.IsInSource)
                throw new InvalidDataException($"Unexpected analyzer diagnostic: {diagnostic}");

            var location = diagnostic.Location.GetLineSpan();
            return new ClockOccurrence(
                new ClockKey(repositoryPath(location.Path), member, diagnostic.Id),
                location.StartLinePosition.Line + 1, diagnostic.Location.SourceSpan.Start);
        }).ToArray();
    }
}
