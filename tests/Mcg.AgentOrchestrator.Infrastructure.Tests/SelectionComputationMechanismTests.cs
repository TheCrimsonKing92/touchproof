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

    [Fact]
    public void WholeTreeDetection_OnlyWalksSyntaxForPossibleDirectoryReaders()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            class Tests
            {
                void WholeTree()
                {
                    var root = VerifiedRepositoryRoot.Find();
                    D\u0069rectory.GetFiles(root, "*", SearchOption.AllDirectories);
                }
                void Irrelevant() => Console.WriteLine(1);
            }
            """, path: "Tests.cs");
        var sources = new ImpactReplayTestSourceIndex([tree]);
        var files = SourceReadingGuardTestClasses.Extract(sources, null);
        var members = Assert.Single(files).Members;
        var reader = Assert.Single(members, member => member.Name == "WholeTree");
        var edges = members.ToDictionary(member => member.Id, member => member.Targets.ToHashSet());
        var scanned = new List<string>();

        var actual = WholeTreeSourceReaderDetector.Read(sources, files, edges, scanned.Add);
        var expected = PreChangeWholeTreeSourceReaderDetector.Read(sources, files, edges);

        Assert.Equal(reader.Id, Assert.Single(expected));
        Assert.Equal(reader.Id, Assert.Single(actual));
        Assert.Equal(reader.Id, Assert.Single(scanned));
    }
}
