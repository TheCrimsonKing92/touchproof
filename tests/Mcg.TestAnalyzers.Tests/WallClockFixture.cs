using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Mcg.TestAnalyzers.Tests;

internal static class WallClockFixture
{
    internal const string Path = "tests/Fixture/ClockCases.cs";
    internal const string Marker = "/* report */";

    private static readonly MetadataReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(System.IO.Path.PathSeparator)
        .Append(typeof(Assert).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => MetadataReference.CreateFromFile(path))
        .ToArray();

    internal static string Method(string body) => $$"""
        using System;
        using System.Diagnostics;
        using System.Threading;
        using System.Threading.Tasks;
        using Xunit;
        using Timer = System.Diagnostics.Stopwatch;

        namespace Fixture
        {
            class Cases
            {
                private long stored;
                private static long Echo(long value) => value;
                private sealed class Counter { public long ElapsedMilliseconds => 1; }

                async Task Check()
                {
                    {{body}}
                }
            }
        }
        """;

    internal static async Task<IReadOnlyList<ClockOccurrence>> Analyze(string source)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, path: Path, cancellationToken: cancellationToken);
        var compilation = CSharpCompilation.Create("ClockFixture", [tree], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics(cancellationToken).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        return await WallClockDiagnostics.Collect(compilation, path => path, cancellationToken);
    }
}
