using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its source and store directories and scopes its parse observations.
public sealed class ContentKeyedProjectInventoryScanTests : IDisposable
{
    private const string Project = "tests/P/P.csproj";
    private const int TestSourceCount = 6;
    private readonly string _root = InfrastructureTestSupport.CreateTempDirectory();
    private string StoreDirectory => Path.Combine(_root, "store");

    [Fact]
    public void SecondRevision_FromSeparateWorktree_ParsesOnlyTheTwoChangedFiles()
    {
        var first = WriteFirstRevision();
        using var cache = AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(StoreDirectory));
        var original = ScanWithExpectedParses(first, TestSourceCount + 1);
        Assert.Equal(TestSourceCount, original.Count);
        Assert.Contains(new AcceptanceTestClassDescriptor("Test0", "lane"), original);

        var second = WriteSecondRevision(first);
        var reused = ScanWithExpectedParses(second, 2);
        Assert.Contains(new AcceptanceTestClassDescriptor("Test0", "lane"), reused);
        Assert.Contains(new AcceptanceTestClassDescriptor("Renamed1", null), reused);
        Assert.Contains(new AcceptanceTestClassDescriptor("Renamed2", null), reused);
        Assert.DoesNotContain(reused, item => item.FullName is "Test1" or "Test2");

        var cold = CopyRevision(second, "cold");
        using var coldCache = AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(storeDirectory: null));
        Assert.Equal(ScanWithExpectedParses(cold, TestSourceCount + 1), reused);
    }

    [Fact]
    public void SyntaxError_ColdAndStoreHeld_StillRefuses()
    {
        const string file = "tests/P/Broken.cs";
        const string broken = "public class Broken {";
        var first = WriteFirstRevision();
        var firstPath = Write(first, file, broken);
        using var cache = AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(StoreDirectory));
        Assert.Equal($"Cannot parse test source '{firstPath}'.", Assert.Throws<InvalidDataException>(
            () => AcceptanceTestClassSourceScanner.ScanProject(first, Project)).Message);

        var store = new AcceptanceTestClassSourceExtractStore(StoreDirectory);
        var hash = AcceptanceTestClassSourceExtractStore.HashText(broken);
        Assert.True(store.TryRead(hash, out _));
        Assert.False(store.TryRead(hash, requireSyntaxClean: true, out _));

        var second = CopyRevision(first, "second");
        var secondPath = Path.GetFullPath(file, second);
        using var parses = AcceptanceTestClassSourceScanner.CountParsesForTests();
        Assert.Equal($"Cannot parse test source '{secondPath}'.", Assert.Throws<InvalidDataException>(
            () => AcceptanceTestClassSourceScanner.ScanProject(second, Project)).Message);
        Assert.Equal(1, parses.Count);
    }

    [Fact]
    public void NonValidatedStoredContent_FirstValidatedScan_ParsesOnce()
    {
        const string source = "class SingleTest { [Xunit.Fact] public void Runs() {} }";
        var first = Path.Combine(_root, "first");
        Write(first, Project, "<Project />");
        var path = Write(first, "tests/P/SingleTest.cs", source);
        using var cache = AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(StoreDirectory));
        var original = AcceptanceTestClassSourceScanner.Scan(first, [path], sourceTexts: null);
        Assert.Equal(new AcceptanceTestClassDescriptor("SingleTest", null), Assert.Single(original));

        var store = new AcceptanceTestClassSourceExtractStore(StoreDirectory);
        var hash = AcceptanceTestClassSourceExtractStore.HashText(source);
        Assert.True(store.TryRead(hash, out _));
        Assert.False(store.TryRead(hash, requireSyntaxClean: true, out _));

        Assert.Equal(original, ScanWithExpectedParses(CopyRevision(first, "second"), 1));
        Assert.True(store.TryRead(hash, requireSyntaxClean: true, out _));
        Assert.Equal(original, ScanWithExpectedParses(CopyRevision(first, "third"), 0));
    }

    [Fact]
    public void ProjectScan_NeverParsesOrRetainsThroughSharedParsedRootCache()
    {
        var first = WriteFirstRevision();
        var second = WriteSecondRevision(first);
        var cold = CopyRevision(second, "cold");
        using var observation = FocusedEvidenceParsedRootCache.Observe(_root);
        using (AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(StoreDirectory)))
        {
            Assert.Contains(new AcceptanceTestClassDescriptor("Test0", "lane"),
                AcceptanceTestClassSourceScanner.ScanProject(first, Project));
            Assert.Contains(new AcceptanceTestClassDescriptor("Test0", "lane"),
                AcceptanceTestClassSourceScanner.ScanProject(second, Project));
        }
        using (AcceptanceTestClassSourceCache.Use(new AcceptanceTestClassSourceCache(storeDirectory: null)))
        {
            Assert.Contains(new AcceptanceTestClassDescriptor("Test0", "lane"),
                AcceptanceTestClassSourceScanner.ScanProject(cold, Project));
        }

        Assert.Equal(0, observation.Total);
        Assert.False(FocusedEvidenceParsedRootCache.Shared.HasPathUnder(_root));
    }

    private static IReadOnlyList<AcceptanceTestClassDescriptor> ScanWithExpectedParses(string root, int expected)
    {
        using var parses = AcceptanceTestClassSourceScanner.CountParsesForTests();
        var classes = AcceptanceTestClassSourceScanner.ScanProject(root, Project);
        Assert.Equal(expected, parses.Count);
        return classes;
    }

    private string WriteFirstRevision()
    {
        var root = Path.Combine(_root, "first");
        Write(root, Project, "<Project><ItemGroup><ProjectReference Include=\"../../src/S/S.csproj\" /></ItemGroup></Project>");
        Write(root, "src/S/S.csproj", "<Project />");
        Write(root, "src/S/Names.cs", "public static class Names { public const string Lane = \"lane\"; }");
        for (var index = 0; index < TestSourceCount; index++)
        {
            var collection = index == 0 ? "[Xunit.Collection(Names.Lane)] " : "";
            Write(root, $"tests/P/Test{index}.cs", $"{collection}class Test{index} {{ [Xunit.Fact] public void Runs() {{}} }}");
        }
        return root;
    }

    private string WriteSecondRevision(string first)
    {
        var root = CopyRevision(first, "second");
        Write(root, "tests/P/Test1.cs", "class Renamed1 { [Xunit.Fact] public void Runs() {} }");
        Write(root, "tests/P/Test2.cs", "class Renamed2 { [Xunit.Fact] public void Runs() {} }");
        return root;
    }

    private string CopyRevision(string source, string name)
    {
        var root = Path.Combine(_root, name);
        foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(root, Path.GetRelativePath(source, path));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(path, destination);
        }
        return root;
    }

    private static string Write(string root, string file, string content)
    {
        var path = Path.GetFullPath(file, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
}
