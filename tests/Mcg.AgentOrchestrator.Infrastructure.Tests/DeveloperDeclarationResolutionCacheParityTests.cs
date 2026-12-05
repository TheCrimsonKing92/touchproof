using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Fixture = DeveloperDeclarationResolutionCacheReuseTests.Fixture;

// Parallel-safe: each case owns its worktree and cache.
public sealed class DeveloperDeclarationResolutionCacheParityTests
{
    [Theory]
    [InlineData("conventional")]
    [InlineData("two projects")]
    [InlineData("undeclared")]
    [InlineData("manifest declared")]
    [InlineData("crosswalk")]
    public void Resolve_CacheHit_MatchesUncachedSelectionAndNotRunOrder(string scenario)
    {
        using var fixture = new Fixture();
        var root = fixture.Root;
        var tests = Fixture.Declaration;
        FindingEvidenceSelection[] expectedSelections = [];
        string[] expectedNotRun = [];

        switch (scenario)
        {
            case "conventional":
                fixture.WriteSource("Project.Tests", "AlphaTests");
                fixture.WriteSource("Project.Tests", "Helper");
                tests = "deferred - Helper, AlphaTests, MissingTests";
                expectedSelections = [new("Project.Tests", "AlphaTests")];
                expectedNotRun = ["MissingTests", "Helper"];
                break;
            case "two projects":
                fixture.WriteSource("Project.Tests", "AlphaTests");
                fixture.WriteSource("Other.Tests", "AlphaTests");
                expectedNotRun = ["AlphaTests"];
                break;
            case "undeclared":
                fixture.WriteSource("Project.Tests", "UnrelatedTests");
                expectedNotRun = ["AlphaTests"];
                break;
            case "manifest declared":
                tests = $"deferred - {DeclaredTestReplayFixture.Version}";
                fixture.WriteManifest(Fixture.DeclaredManifest);
                expectedSelections = [new("declared-project", DeclaredTestReplayFixture.Version)];
                break;
            case "crosswalk":
                tests = $"deferred - {CrosswalkFocusedEvidenceTests.File}";
                fixture.WriteManifest(CrosswalkFocusedEvidenceTests.Manifest);
                expectedSelections = [new("crosswalk selection", CrosswalkFocusedEvidenceTests.File)];
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        fixture.Resolve(tests);
        Assert.Equal(1, fixture.UncachedResolves);
        var cached = fixture.Resolve(tests);
        var uncached = DeveloperDeferredTestSelections.Resolve(root, tests);

        Assert.Equal(1, fixture.UncachedResolves);
        Assert.Equal(expectedSelections, uncached.Selections.ToArray());
        Assert.Equal(expectedNotRun, uncached.NotRun.ToArray());
        Assert.Equal(uncached.Selections.ToArray(), cached.Selections.ToArray());
        Assert.Equal(uncached.NotRun.ToArray(), cached.NotRun.ToArray());
    }
}
