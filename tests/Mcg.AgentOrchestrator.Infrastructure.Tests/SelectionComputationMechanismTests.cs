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
    public void InventoryAndGuardIndex_ShareOneColdParsePerSource()
    {
        var checkout = Directory.CreateTempSubdirectory("mcg-shared-parse-");
        try
        {
            var path = Path.Combine(checkout.FullName, "Tests.cs");
            var source = """
                global using DerivedFact = Xunit.FactAttribute;
                namespace Sample;
                record Container
                {
                    class Collections
                    {
                        public const string Name = "sample";
                    }
                    [Collection(Collections.Name)]
                    class Test
                    {
                        [DerivedFact] void Runs() { void Local() {} Local(); }
                    }
                }
                """ + $"\n// {checkout.Name}";
            File.WriteAllText(path, source, Encoding.Unicode);
            using var cache = AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(null));
            using var inventoryParses = AcceptanceTestClassSourceScanner.CountParsesForTests();
            using var indexParses = FocusedEvidenceParsedRootCache.Observe(checkout.FullName);
            var parsedSources = new ImpactReplayTestSourceIndex.ParsedSources();

            var classes = AcceptanceTestClassSourceScanner.Scan(checkout.FullName, [path], sourceTexts: null, parsedSources);
            var index = new ImpactReplayTestSourceIndex([path], parsedSources: parsedSources);
            var tree = Assert.Single(index.Trees);

            Assert.Equal(new AcceptanceTestClassDescriptor("Sample.Test", "sample"), Assert.Single(classes));
            Assert.Equal(1, inventoryParses.Count);
            Assert.Equal(0L, indexParses.Total);
            Assert.Equal(path, tree.FilePath);
            Assert.Equal(JsonSerializer.Serialize(PreChangeAcceptanceTestClassExtraction.ExtractText(source)),
                JsonSerializer.Serialize(AcceptanceTestClassSourceScanner.ExtractRoot(tree.GetRoot())));

            var changedSource = source.Replace("sample", "changed collection", StringComparison.Ordinal);
            File.WriteAllText(path, changedSource, Encoding.Unicode);
            var changedIndex = new ImpactReplayTestSourceIndex([path], parsedSources: parsedSources);
            Assert.Equal(changedSource, Assert.Single(changedIndex.Trees).GetText().ToString());
            Assert.Equal(1L, indexParses.CountFor(path));
        }
        finally
        {
            checkout.Delete(recursive: true);
        }
    }

    [Fact]
    public void GuardExtraction_OnlyBindsExpressionsThatCanContributeGuardFacts()
    {
        var calls = CSharpSyntaxTree.ParseText("""
            using Alias = Helper;
            class Tests
            {
                public void Run(RepositorySourceSnapshotCache cache)
                {
                    System.GC.KeepAlive(null);
                    cache?.Get();
                    Helper.@Read(cache);
                    var _ = new Helper(cache);
                    var alias = new Alias(cache);
                    var exception = new System.Exception();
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
        Assert.Contains("new Alias(cache)", bound);
        Assert.DoesNotContain("new System.Exception()", bound);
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
                    Traverse(root);
                }
                void Traverse(string root)
                {
                    D\u0069rectory.GetFiles(root, "*", SearchOption.AllDirectories);
                }
                void UnreachableTraversal() => Directory.GetFiles(".", "*", SearchOption.AllDirectories);
                void Irrelevant() => Console.WriteLine(1);
            }
            """, path: "Tests.cs");
        var sources = new ImpactReplayTestSourceIndex([tree]);
        var files = SourceReadingGuardTestClasses.Extract(sources, null);
        var members = Assert.Single(files).Members;
        var reader = Assert.Single(members, member => member.Name == "WholeTree");
        var helper = Assert.Single(members, member => member.Name == "Traverse");
        var edges = members.ToDictionary(member => member.Id, member => member.Targets.ToHashSet());
        var scanned = new List<string>();

        var actual = WholeTreeSourceReaderDetector.Read(sources, files, edges, scanned.Add);
        var expected = PreChangeWholeTreeSourceReaderDetector.Read(sources, files, edges);

        Assert.Equal(reader.Id, Assert.Single(expected));
        Assert.Equal(reader.Id, Assert.Single(actual));
        Assert.Equal(helper.Id, Assert.Single(scanned));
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
