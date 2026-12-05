using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the fixture, counters and source facts belong to this test.
public sealed class DeveloperDeferredTestSelectionSourceReuseTests
{
    [Fact]
    public void Resolve_DifferentDeclarationInSameProject_ReusesSourceWork()
    {
        using var fixture = new DeveloperDeferredTestSelectionFixture();
        var enumerations = 0;
        var reads = 0;
        var parsedRoots = new FocusedEvidenceParsedRootCache.Store(FocusedEvidenceParsedRootCache.Capacity, path =>
        {
            reads++;
            return File.OpenRead(path);
        });
        var facts = new DeferredTestSourceFacts(
            (path, pattern) =>
            {
                enumerations++;
                return pattern is null ? Directory.EnumerateDirectories(path) : Directory.EnumerateFiles(path, pattern);
            },
            path =>
            {
                reads++;
                return File.ReadAllText(path);
            },
            path => CSharpSourceFileRootReader.ReadFile(parsedRoots, path).Root);

        var first = DeveloperDeferredTestSelections.Resolve(fixture.Root, "deferred - AlphaHelper", null, facts);
        var firstEnumerations = enumerations;
        var firstReads = reads;
        var second = DeveloperDeferredTestSelections.Resolve(fixture.Root, "deferred - BetaHelper", null, facts);

        Assert.Equal(new FindingEvidenceSelection("Main.Tests", "AlphaHelper"), Assert.Single(first.Selections));
        Assert.Equal(new FindingEvidenceSelection("Main.Tests", "BetaHelper"), Assert.Single(second.Selections));
        Assert.Empty(first.NotRun);
        Assert.Empty(second.NotRun);
        var secondEnumerations = enumerations - firstEnumerations;
        var secondReads = reads - firstReads;
        Assert.True(secondEnumerations < firstEnumerations,
            $"Directory enumerations: first {firstEnumerations}, second {secondEnumerations}");
        Assert.True(secondReads < firstReads, $"Source reads: first {firstReads}, second {secondReads}");
    }
}
