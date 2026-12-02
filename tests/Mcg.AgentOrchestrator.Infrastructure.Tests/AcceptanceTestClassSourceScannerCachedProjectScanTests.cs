using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AcceptanceTestClassSourceScannerCachedProjectScanTests : IDisposable
{
    private const string Project = "Fixture.csproj";
    private const string ConstantsFile = "Collections.cs";
    private static readonly (string Name, string Text)[] Sources =
    [
        ("BaseFacts.cs", """
            namespace Fixture;
            public abstract class BaseFacts { [Xunit.Fact] public void Runs() {} }
            """),
        ("TestClasses.cs", """
            namespace Fixture;
            public class InheritedTests : BaseFacts {}
            [Xunit.Collection(Collections.Name)]
            public class CollectionTests { [Xunit.Fact] public void Runs() {} }
            """),
        (ConstantsFile, """
            namespace Fixture;
            public static class Collections { public const string Name = "fixture"; }
            """)
    ];

    private readonly string _root = Directory.CreateTempSubdirectory("cached-project-scan-").FullName;
    private readonly AcceptanceTestClassSourceCache _cache = new(storeDirectory: null);

    public AcceptanceTestClassSourceScannerCachedProjectScanTests()
    {
        File.WriteAllText(Path.Combine(_root, Project), "<Project />");
        foreach (var (name, text) in Sources)
            File.WriteAllText(Path.Combine(_root, name), text);
    }

    [Fact]
    public void WarmScan_ReusesAllParsesAndReturnsTheSameInventory()
    {
        using var cacheScope = AcceptanceTestClassSourceCache.Use(_cache);
        IReadOnlyList<AcceptanceTestClassDescriptor> cold;
        using (var coldParses = AcceptanceTestClassSourceScanner.CountParsesForTests())
        {
            cold = Scan();
            Assert.Equal(Sources.Length, coldParses.Count);
        }
        var cachedParses = _cache.ParsedFileCount;
        Assert.Equal(Sources.Length, cachedParses);

        using var warmParses = AcceptanceTestClassSourceScanner.CountParsesForTests();
        Assert.Equal(cold, Scan());
        Assert.Equal(0, warmParses.Count);
        Assert.Equal(cachedParses, _cache.ParsedFileCount);
    }

    [Fact]
    public void CachedInventory_MatchesSourceTextsForInheritedFactsAndCollectionConstants()
    {
        using var cacheScope = AcceptanceTestClassSourceCache.Use(_cache);
        var paths = FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(_root, Project);
        var expected = AcceptanceTestClassSourceScanner.ScanSourceTexts(paths.Select(File.ReadAllText));
        Assert.Equal(new[]
        {
            new AcceptanceTestClassDescriptor("Fixture.CollectionTests", "fixture"),
            new AcceptanceTestClassDescriptor("Fixture.InheritedTests", null)
        }, expected);

        Assert.Equal(expected, Scan());
        using var warmParses = AcceptanceTestClassSourceScanner.CountParsesForTests();
        Assert.Equal(expected, Scan());
        Assert.Equal(0, warmParses.Count);
    }

    [Fact]
    public void SyntaxErrorRewrite_RefusesColdAndWarmUntilTheRepairedFileIsParsed()
    {
        using var cacheScope = AcceptanceTestClassSourceCache.Use(_cache);
        Assert.Equal(Scan(), Scan());
        var path = Path.Combine(_root, ConstantsFile);
        Rewrite(path, "namespace Fixture; public class Broken {");

        var message = $"Cannot parse test source '{path}'.";
        using (var invalidParses = AcceptanceTestClassSourceScanner.CountParsesForTests())
        {
            Assert.Equal(message, Assert.Throws<InvalidDataException>(() => Scan()).Message);
            Assert.Equal(1, invalidParses.Count);
        }
        using (var warmParses = AcceptanceTestClassSourceScanner.CountParsesForTests())
        {
            Assert.Equal(message, Assert.Throws<InvalidDataException>(() => Scan()).Message);
            Assert.Equal(0, warmParses.Count);
        }

        var priorFileParses = _cache.ParseCountForTests(_root, path);
        Rewrite(path, """
            namespace Fixture;
            public static class Collections { public const string Name = "fixture"; }
            public class RepairedTests { [Xunit.Fact] public void Runs() {} }
            """);

        using var repairedParses = AcceptanceTestClassSourceScanner.CountParsesForTests();
        Assert.Contains(new AcceptanceTestClassDescriptor("Fixture.RepairedTests", null), Scan());
        Assert.Equal(1, repairedParses.Count);
        Assert.Equal(priorFileParses + 1, _cache.ParseCountForTests(_root, path));
    }

    private IReadOnlyList<AcceptanceTestClassDescriptor> Scan() =>
        AcceptanceTestClassSourceScanner.ScanProject(_root, Project, new SelectionSourceTexts());

    private static void Rewrite(string path, string text)
    {
        var previousWrite = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, previousWrite.AddSeconds(2));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
