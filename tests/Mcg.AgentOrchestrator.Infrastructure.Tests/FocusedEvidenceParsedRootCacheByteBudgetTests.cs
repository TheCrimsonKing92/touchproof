using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class FocusedEvidenceParsedRootCacheByteBudgetTests : IDisposable
{
    private readonly string _root = InfrastructureTestSupport.CreateTempDirectory();

    [Fact]
    public void OverBudget_EvictsLeastRecentlyUsedContentAcrossPaths()
    {
        const string alphaSource = "class Alpha {}";
        var alpha = WriteSource("Alpha.cs", alphaSource);
        var alphaCopy = WriteSource("AlphaCopy.cs", alphaSource);
        var bravo = WriteSource("Bravo.cs", "class Bravo {}");
        var gamma = WriteSource("Gamma.cs", "class Gamma {}");
        var alphaBytes = new FileInfo(alpha).Length;
        var bravoBytes = new FileInfo(bravo).Length;
        var gammaBytes = new FileInfo(gamma).Length;
        var budget = alphaBytes + Math.Max(bravoBytes, gammaBytes);
        var store = new FocusedEvidenceParsedRootCache.Store(16, budget);
        using var parses = FocusedEvidenceParsedRootCache.Observe(_root);

        CSharpSourceFileRootReader.ReadFile(store, alpha);
        Assert.Equal(alphaBytes, store.ResidentSourceBytes);
        CSharpSourceFileRootReader.ReadFile(store, bravo);
        Assert.Equal(alphaBytes + bravoBytes, store.ResidentSourceBytes);
        CSharpSourceFileRootReader.ReadFile(store, alphaCopy);
        Assert.Equal(alphaBytes + bravoBytes, store.ResidentSourceBytes);
        Assert.Equal(0, parses.CountFor(alphaCopy));

        CSharpSourceFileRootReader.ReadFile(store, gamma);
        Assert.Equal(alphaBytes + gammaBytes, store.ResidentSourceBytes);
        CSharpSourceFileRootReader.ReadFile(store, alpha);
        Assert.Equal(alphaBytes + gammaBytes, store.ResidentSourceBytes);
        Assert.Equal(1, parses.CountFor(alpha));

        CSharpSourceFileRootReader.ReadFile(store, bravo);
        Assert.Equal(alphaBytes + bravoBytes, store.ResidentSourceBytes);
        Assert.Equal(2, parses.CountFor(bravo));
    }

    [Fact]
    public void OversizedFile_ReturnsParsedSourceWithoutDisplacingResidents()
    {
        var resident = WriteSource("Small.cs", "class Small {}");
        const string oversizedSource = "class Oversized { int Value; }";
        var oversized = WriteSource("Oversized.cs", oversizedSource);
        var budget = new FileInfo(resident).Length;
        Assert.True(new FileInfo(oversized).Length > budget);
        var store = new FocusedEvidenceParsedRootCache.Store(16, budget);
        using var parses = FocusedEvidenceParsedRootCache.Observe(_root);
        CSharpSourceFileRootReader.ReadFile(store, resident);
        Assert.Equal(budget, store.ResidentSourceBytes);

        var parsed = CSharpSourceFileRootReader.ReadFile(store, oversized);

        Assert.Equal("Oversized", Assert.Single(parsed.Names).SimpleName);
        Assert.Equal(oversizedSource, parsed.Root.ToFullString());
        Assert.Equal(budget, store.ResidentSourceBytes);
        Assert.Equal(1, store.Count);
        CSharpSourceFileRootReader.ReadFile(store, resident);
        Assert.Equal(1, parses.CountFor(resident));
        CSharpSourceFileRootReader.ReadFile(store, oversized);
        Assert.Equal(2, parses.CountFor(oversized));
        Assert.Equal(budget, store.ResidentSourceBytes);
    }

    [Fact]
    public void EvictedFile_ReparsesWithEquivalentNamesTextAndDiagnostics()
    {
        const string source = "namespace Example; class Broken {";
        var path = WriteSource("Broken.cs", source);
        var other = WriteSource("Other.cs", "class Other {}");
        var replacement = WriteSource("Replacement.cs", "class Replacement {}" + new string(' ', 64));
        var budget = new FileInfo(replacement).Length;
        var store = new FocusedEvidenceParsedRootCache.Store(16, budget);
        using var parses = FocusedEvidenceParsedRootCache.Observe(_root);
        var first = CSharpSourceFileRootReader.ReadFile(store, path);
        CSharpSourceFileRootReader.ReadFile(store, other);
        Assert.Equal(2, store.Count);

        CSharpSourceFileRootReader.ReadFile(store, replacement);
        Assert.Equal(1, store.Count);
        Assert.Equal(budget, store.ResidentSourceBytes);
        var second = CSharpSourceFileRootReader.ReadFile(store, path);

        Assert.Equal(2, parses.CountFor(path));
        Assert.Equal("Example.Broken", Assert.Single(first.Names).QualifiedName);
        Assert.Equal(first.Names.ToArray(), second.Names.ToArray());
        Assert.Equal(source, first.Root.ToFullString());
        Assert.Equal(first.Root.ToFullString(), second.Root.ToFullString());
        var diagnostics = first.Root.GetDiagnostics().Select(diagnostic => diagnostic.ToString()).ToArray();
        Assert.NotEmpty(diagnostics);
        Assert.Equal(diagnostics, second.Root.GetDiagnostics().Select(diagnostic => diagnostic.ToString()).ToArray());
        Assert.Equal(path, second.Root.SyntaxTree.FilePath);
    }

    [Fact]
    public void SharedStore_UsesNamed32MiBSourceByteBudget()
    {
        Assert.Equal(32L * 1024 * 1024, FocusedEvidenceParsedRootCache.SourceByteBudget);
        Assert.Equal(FocusedEvidenceParsedRootCache.SourceByteBudget, FocusedEvidenceParsedRootCache.Shared.SourceByteBudget);
    }

    private string WriteSource(string fileName, string source)
    {
        var path = Path.Combine(_root, fileName);
        File.WriteAllText(path, source, Encoding.UTF8);
        return path;
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
}
