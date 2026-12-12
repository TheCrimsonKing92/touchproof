using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: all lookups, cache instances and parse observations are fixture-local.
public sealed class FocusedEvidenceParsedRootCacheRetainedByteBudgetTests
{
    [Fact]
    public void Read_OverEstimatedByteBudget_EvictsLeastRecentlyUsedTree()
    {
        using var fixture = new RepositoryTestReachTests.RepositoryFixture();
        var alpha = Write("Alpha", "class Alpha { int Value; }");
        var bravo = Write("Bravo", "class Bravo { int Value; }");
        var delta = Write("Delta", "class Delta { int Value; }");
        var oversized = Write("Oversized", $"class Oversized {{ {new string(' ', 4096)} }}");
        var sizing = new FocusedEvidenceParsedRootCache.Store(16);
        CSharpSourceFileRootReader.ReadFile(sizing, alpha);
        var budget = 2 * sizing.EstimatedRetainedBytes;
        Assert.True(budget > 0);

        var store = new FocusedEvidenceParsedRootCache.Store(16, long.MaxValue, retainedByteBudget: budget);
        using var parses = FocusedEvidenceParsedRootCache.Observe(fixture.Root);
        Read(alpha);
        Read(bravo);
        Assert.Equal(2, store.Count);
        Read(alpha);
        Read(delta);
        Assert.Equal(2, store.Count);
        Read(alpha);
        Read(delta);
        Assert.Equal(1, parses.CountFor(alpha));
        Assert.Equal(1, parses.CountFor(delta));
        Read(bravo);
        Assert.Equal(2, parses.CountFor(bravo));

        var beforeOversized = store.MeasureSize();
        Assert.Equal("Oversized", Assert.Single(Read(oversized).Names).SimpleName);
        Assert.Equal(beforeOversized, store.MeasureSize());
        Read(oversized);
        Assert.Equal(2, parses.CountFor(oversized));
        Assert.Equal(beforeOversized, store.MeasureSize());

        string Write(string name, string text)
        {
            var path = name + ".cs";
            fixture.Write(path, text);
            return Path.Combine(fixture.Root, path);
        }

        FocusedEvidenceParsedRootCache.ParsedFile Read(string path)
        {
            var file = CSharpSourceFileRootReader.ReadFile(store, path);
            Assert.InRange(store.EstimatedRetainedBytes, 1, budget);
            return file;
        }
    }

    [Fact]
    public void Store_DefaultIs64MiBAndZeroBudgetDisablesRetention()
    {
        Assert.Equal(64L * 1024 * 1024, FocusedEvidenceParsedRootCache.RetainedByteBudget);
        Assert.Equal(FocusedEvidenceParsedRootCache.RetainedByteBudget, FocusedEvidenceParsedRootCache.Shared.RetainedByteBudget);
        using var fixture = new RepositoryTestReachTests.RepositoryFixture();
        var path = Path.Combine(fixture.Root, RepositoryTestReachTests.RepositoryFixture.Source);
        var store = new FocusedEvidenceParsedRootCache.Store(16, long.MaxValue, retainedByteBudget: 0);
        using var parses = FocusedEvidenceParsedRootCache.Observe(fixture.Root);
        CSharpSourceFileRootReader.ReadFile(store, path);
        CSharpSourceFileRootReader.ReadFile(store, path);
        Assert.Equal(2, parses.CountFor(path));
        Assert.Equal(0, store.Count);
        Assert.Equal(0, store.EstimatedRetainedBytes);
    }
}
