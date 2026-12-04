using System.Collections.Concurrent;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ValidatedProjectScanReuseTests : IDisposable
{
    private const string Project =
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    private const int SourceCount = 200;
    private readonly string _root = Directory.CreateTempSubdirectory("validated-project-scan-").FullName;
    private readonly AcceptanceTestClassSourceCache _cache = new(storeDirectory: null);
    private readonly string[] _sources;

    public ValidatedProjectScanReuseTests()
    {
        var project = Path.Combine(_root, Project);
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(project)!).FullName;
        _sources = Enumerable.Range(0, SourceCount)
            .Select(index => Path.Combine(directory, $"Fixture{index:D3}.cs")).ToArray();
        var compileItems = string.Concat(_sources.Select(path => $"<Compile Update=\"{Path.GetFileName(path)}\" />"));
        File.WriteAllText(project, $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{compileItems}</ItemGroup></Project>");
        for (var index = 0; index < _sources.Length - 1; index++)
            File.WriteAllText(_sources[index],
                $"namespace Fixture; public class Source{index}Tests {{ [Xunit.Fact] public void Runs() {{}} }}");
        File.WriteAllText(_sources[^1], """
            namespace Fixture
            {
                public static class Collections { public const string Name = "local-constant"; }
                [Xunit.Collection("literal")]
                [Xunit.Trait("Isolation", "isolated-resource")]
                public abstract class BaseFacts { [Xunit.Fact] public void Runs() {} }
                public class InheritedTests : BaseFacts {}
                [Xunit.Collection(Collections.Name)]
                public class Container
                {
                    [Xunit.Collection(Collections.Name)]
                    public class NestedTests { [Xunit.Fact] public void Runs() {} }
                }
                public class DuplicateTests { [Xunit.Fact] public void Runs() {} }
            }
            namespace Other { public class DuplicateTests { [Xunit.Fact] public void Runs() {} } }
            """);
    }

    [Theory]
    [InlineData("fresh-snapshot", 0)]
    [InlineData("fresh-snapshot", 3)]
    [InlineData("forgotten", 0)]
    [InlineData("forgotten", 3)]
    [InlineData("sibling-replacement", 0)]
    [InlineData("sibling-replacement", 3)]
    [InlineData("evicted", 0)]
    [InlineData("evicted", 3)]
    public void SecondScan_ReadsAndParsesOnlyRewrittenSources(string scenario, int changedCount)
    {
        using var cacheScope = AcceptanceTestClassSourceCache.Use(_cache);
        var cold = Scan();
        Assert.NotEmpty(cold);
        Assert.Equal(SourceCount, _cache.ParsedFileCount);

        switch (scenario)
        {
            case "fresh-snapshot":
                Assert.Equal(SourceCount, _cache.CachedPathsForTests(_root).Count);
                break;
            case "forgotten":
                _cache.Forget(_root);
                Assert.Empty(_cache.CachedPathsForTests(_root));
                break;
            case "sibling-replacement":
                _cache.Extract(_root, [_sources[0]]);
                Assert.Equal(_sources[0], Assert.Single(_cache.CachedPathsForTests(_root)));
                break;
            case "evicted":
                for (var index = 0; index <= AcceptanceTestClassSourceCache.MaxWorktrees; index++)
                    _cache.Extract(Path.Combine(_root, $"OtherRoot{index}"), []);
                Assert.Empty(_cache.CachedPathsForTests(_root));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        var rewritten = _sources.Take(changedCount).ToArray();
        for (var index = 0; index < rewritten.Length; index++)
            Rewrite(rewritten[index], $"public class RewrittenSource{index}Tests {{ [Xunit.Fact] public void Runs() {{}} }}\n");

        var reads = new ConcurrentQueue<string>();
        var before = _cache.ParsedFileCount;
        using var parses = AcceptanceTestClassSourceScanner.CountParsesForTests();
        var warm = SelectionFileReadProbe.Observe((_, path, _) =>
        {
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) reads.Enqueue(path);
        }, Scan);

        Assert.Equal(rewritten.Order(StringComparer.Ordinal), reads.Order(StringComparer.Ordinal));
        Assert.Equal(changedCount, parses.Count);
        Assert.Equal(changedCount, _cache.ParsedFileCount - before);
        var removed = Enumerable.Range(0, changedCount).Select(index => $"Fixture.Source{index}Tests")
            .ToHashSet(StringComparer.Ordinal);
        var added = Enumerable.Range(0, changedCount)
            .Select(index => new AcceptanceTestClassDescriptor($"RewrittenSource{index}Tests", null));
        Assert.Equal(cold.Where(item => !removed.Contains(item.FullName)).Concat(added)
            .OrderBy(item => item.FullName, StringComparer.Ordinal), warm);
    }

    [Fact]
    public void InventoryAndNameResolution_MatchStrictScanBeforeAndAfterForget()
    {
        var strict = StrictScan();
        Assert.Contains(new AcceptanceTestClassDescriptor("Fixture.InheritedTests", "literal", "isolated-resource"), strict);
        Assert.Contains(new AcceptanceTestClassDescriptor("Fixture.Container+NestedTests", "local-constant"), strict);

        using var cacheScope = AcceptanceTestClassSourceCache.Use(_cache);
        Assert.Equal(strict, Scan());
        _cache.Forget(_root);
        using var parses = AcceptanceTestClassSourceScanner.CountParsesForTests();
        var reused = Scan();
        Assert.Equal(strict, reused);
        Assert.Equal(0, parses.Count);

        foreach (var (names, expected) in new (string[] Names, string? Expected)[]
                 {
                     (["InheritedTests"], null),
                     (["InheritedTests", "DuplicateTests"], "DuplicateTests"),
                     (["InheritedTests", "MissingTests"], "MissingTests")
                 })
        {
            Assert.Equal(expected, PreTesterReverseDependencySelections.FirstUnresolvedClass(names, strict));
            Assert.Equal(expected, PreTesterReverseDependencySelections.FirstUnresolvedClass(names, reused));
        }
    }

    [Fact]
    public void SyntaxError_StillRefusesInventoryAfterForgetWithoutReadingOrParsing()
    {
        var broken = Path.Combine(Path.GetDirectoryName(_sources[0])!, "Broken.cs");
        File.WriteAllText(broken, "public class Broken {");
        Assert.Equal($"Cannot parse test source '{broken}'.", Assert.Throws<InvalidDataException>(StrictScan).Message);

        using var cacheScope = AcceptanceTestClassSourceCache.Use(_cache);
        Assert.Empty(Scan());
        Assert.Equal(SourceCount + 1, _cache.ParsedFileCount);
        _cache.Forget(_root);
        using var parses = AcceptanceTestClassSourceScanner.CountParsesForTests();
        var reads = new ConcurrentQueue<string>();
        var reused = SelectionFileReadProbe.Observe((_, path, _) => reads.Enqueue(path), Scan);

        string[] names = ["InheritedTests", "DuplicateTests"];
        Assert.Empty(reused);
        Assert.Equal(PreTesterReverseDependencySelections.FirstUnresolvedClass(names, []),
            PreTesterReverseDependencySelections.FirstUnresolvedClass(names, reused));
        Assert.Equal(names[0], PreTesterReverseDependencySelections.FirstUnresolvedClass(names, reused));
        Assert.Equal(0, parses.Count);
        Assert.DoesNotContain(reads, path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RetainedExtract_DoesNotReplaceAnEarlierSnapshotOrRestampItsText()
    {
        using var cacheScope = AcceptanceTestClassSourceCache.Use(_cache);
        var earlier = new SelectionSourceTexts();
        earlier.Read(_sources[0]);
        Rewrite(_sources[0], "public class UpdatedTests { [Xunit.Fact] public void Runs() {} }\n");
        Assert.Contains(new AcceptanceTestClassDescriptor("UpdatedTests", null), Scan());
        _cache.Forget(_root);

        var fromEarlierSnapshot = PreTesterReverseDependencySelections.ReadClassNameInventory(_root, earlier);
        Assert.Contains(new AcceptanceTestClassDescriptor("Fixture.Source0Tests", null), fromEarlierSnapshot);
        Assert.DoesNotContain(new AcceptanceTestClassDescriptor("UpdatedTests", null), fromEarlierSnapshot);
        Assert.Contains(new AcceptanceTestClassDescriptor("UpdatedTests", null), Scan());
    }

    [Fact]
    public void SnapshotScannerWithoutClassNameResolution_DoesNotUseRetainedExtracts()
    {
        using var cacheScope = AcceptanceTestClassSourceCache.Use(_cache);
        var expected = Scan();
        _cache.Forget(_root);
        using var parses = AcceptanceTestClassSourceScanner.CountParsesForTests();

        Assert.Equal(expected, AcceptanceTestClassSourceScanner.ScanProject(_root, Project, new SelectionSourceTexts()));
        Assert.Equal(SourceCount, parses.Count);
    }

    private AcceptanceTestClassDescriptor[] Scan() =>
        PreTesterReverseDependencySelections.ReadClassNameInventory(_root, new SelectionSourceTexts()).ToArray();

    private AcceptanceTestClassDescriptor[] StrictScan()
    {
        using var cacheScope = AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(storeDirectory: null));
        return AcceptanceTestClassSourceScanner.ScanProject(_root, Project).ToArray();
    }

    private static void Rewrite(string path, string text)
    {
        var earlierWrite = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, earlierWrite.AddSeconds(2));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
