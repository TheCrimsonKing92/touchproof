using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: the guard extractor reads immutable in-memory syntax trees.
public sealed class SelectionComputationMechanismTests
{
    [Fact]
    public void GuardExtraction_OnlyBindsExpressionsThatCanContributeGuardFacts()
    {
        var calls = CSharpSyntaxTree.ParseText("""
            class Tests
            {
                public void Run(RepositorySourceSnapshotCache cache)
                {
                    System.GC.KeepAlive(null);
                    cache?.Get();
                    Helper.@Read(cache);
                    var _ = new Helper(cache);
                    Helper.op_Addition(null, null);
                }
            }
            """, path: "Tests.cs");
        var declarations = CSharpSyntaxTree.ParseText("""
            class RepositorySourceSnapshotCache
            {
                public void Get() {}
            }
            class Helper
            {
                public Helper(RepositorySourceSnapshotCache cache) => cache.Get();
                public static void @Read(RepositorySourceSnapshotCache cache) => cache.Get();
                public static Helper operator +(Helper left, Helper right) => left;
            }
            """, path: "Support.cs");
        var sources = new ImpactReplayTestSourceIndex([calls, declarations]);
        var bound = new ConcurrentBag<string>();

        var actual = SourceReadingGuardTestClasses.Extract(sources, null, expression => bound.Add(expression.ToString()));
        var expected = PreChangeSelectionSourceGuards.Extract(sources, null);

        Assert.DoesNotContain("System.GC.KeepAlive(null)", bound);
        Assert.DoesNotContain("System.GC.KeepAlive", bound);
        Assert.Contains(".Get()", bound);
        Assert.Contains("Helper.@Read(cache)", bound);
        Assert.Contains("new Helper(cache)", bound);
        Assert.Contains("Helper.op_Addition(null, null)", bound);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
    }
}
