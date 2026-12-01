using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: the tests use in-memory trees or a private checkout.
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

    [Fact]
    public void AssemblyBinding_SkipsFocusedEvidenceDeclarationIndex()
    {
        var checkout = Directory.CreateTempSubdirectory("mcg-assembly-binding-");
        try
        {
            checkout.CreateSubdirectory("Production");
            checkout.CreateSubdirectory("Tests");
            var production = Path.Combine(checkout.FullName, "Production", "Marker.cs");
            File.WriteAllText(production, $"namespace Production; public class Marker {{}} // {checkout.Name}", Encoding.Unicode);
            File.WriteAllText(Path.Combine(checkout.FullName, "Production", "Production.csproj"), "<Project />");

            var project = Path.Combine(checkout.FullName, "Tests", "Tests.csproj");
            File.WriteAllText(project, """
                <Project><ItemGroup><ProjectReference Include="../Production/Production.csproj" /></ItemGroup></Project>
                """);
            var sourcePath = Path.Combine(checkout.FullName, "Tests", "Guard.cs");
            const string source = """
                class DependencyIndexCache { public static void Get(System.Reflection.Assembly assembly) {} }
                class Guard { void Check() => DependencyIndexCache.Get(typeof(Production.Marker).Assembly); }
                """;
            File.WriteAllText(sourcePath, source);
            var tree = CSharpSyntaxTree.ParseText(source, path: sourcePath);
            var sources = new ImpactReplayTestSourceIndex([tree], [new(project, true, [sourcePath])], checkout.FullName);
            var call = Assert.Single(tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>());
            var scans = new AssemblyScanningGuardTestClasses.ScanFile(SourceReaderFileFacts.Hash(source), source.Length, [call.SpanStart]);
            var classes = new AcceptanceTestClassDescriptor("Guard", null, null);
            string[] changed = ["Production/Marker.cs"];

            using var focusedParses = FocusedEvidenceParsedRootCache.Observe(checkout.FullName);
            var actual = AssemblyScanningGuardTestClasses.Match(sources, [scans], [classes], changed);
            Assert.Equal(0L, focusedParses.CountFor(production));

            var expected = PreChangeAssemblyScanningGuardTestClasses.Match(sources, [scans], [classes], changed);
            Assert.Equal(1L, focusedParses.CountFor(production));
            var reason = Assert.Single(actual);
            Assert.Equal(Assert.Single(expected), reason);
            Assert.Equal(new("Guard", "assembly-scan", "Production/Production.csproj"), reason);
        }
        finally
        {
            checkout.Delete(recursive: true);
        }
    }
}
