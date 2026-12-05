using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each case owns its fixture and source facts.
public sealed class DeveloperDeferredTestSelectionFixtureTreeParityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resolve_FallbackFixture_PreservesSelectionsAndNotRunOrder(bool reuseSourceFacts)
    {
        using var fixture = new DeveloperDeferredTestSelectionFixture();
        var facts = reuseSourceFacts ? new DeferredTestSourceFacts() : null;
        var result = DeveloperDeferredTestSelections.Resolve(fixture.Root,
            "deferred - UniqueTests, DuplicateTests, PlainHelper, RepeatedTests, MissingTests, AlphaHelper",
            null, facts);

        Assert.Equal<FindingEvidenceSelection>(
            [new("Main.Tests", "UniqueTests"), new("Main.Tests", "RepeatedTests"), new("Main.Tests", "AlphaHelper")],
            result.Selections);
        Assert.Equal(["DuplicateTests", "MissingTests", "PlainHelper"], result.NotRun);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveNames_UniqueSourceRequired_PreservesSelectionsAndNotRunOrder(bool reuseSourceFacts)
    {
        using var fixture = new DeveloperDeferredTestSelectionFixture();
        string[] names = ["UniqueTests", "DuplicateTests", "PlainHelper", "RepeatedTests", "MissingTests", "AlphaHelper"];
        var result = reuseSourceFacts
            ? DeveloperDeferredTestSelections.ResolveNames(fixture.Root, names, true, new DeferredTestSourceFacts())
            : DeveloperDeferredTestSelections.ResolveNames(fixture.Root, names, requireUniqueSourceFile: true);

        Assert.Equal<FindingEvidenceSelection>(
            [new("Main.Tests", "UniqueTests"), new("Main.Tests", "PlainHelper"), new("Main.Tests", "AlphaHelper")],
            result.Selections);
        Assert.Equal(["DuplicateTests", "RepeatedTests", "MissingTests"], result.NotRun);
    }
}
