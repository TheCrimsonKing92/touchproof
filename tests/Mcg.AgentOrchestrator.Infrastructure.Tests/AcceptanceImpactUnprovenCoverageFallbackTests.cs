using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Fixture = PreTesterCoupledClassSelectionsTests.Fixture;

// Parallel-safe: each test creates its own repository and project inventory.
public sealed class AcceptanceImpactUnprovenCoverageFallbackTests
{
    [Fact]
    public void LiveStopsAtHopTwoThroughCycleWithoutSelectingUnrelatedClasses()
    {
        using var fixture = new Fixture();
        ArrangeCoverageChain(fixture);
        fixture.Write("src/Mcg.AgentOrchestrator.Core/Second.cs", "public class Second { First input; Fourth cycle; }");
        fixture.Write("src/Mcg.AgentOrchestrator.Core/Fourth.cs", "public class Fourth { Second input; }");
        fixture.Test("ThirdHopTests", "Second");
        fixture.Test("FourthHopTests", "Fourth");

        var baseline = BeforeWidening(fixture);
        var live = AcceptanceImpactSelectionReader.ReadLive(fixture.Root, [Fixture.Source]).Selection;

        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, baseline.Outcome);
        Assert.DoesNotContain("ThirdHopTests", baseline.TestClassNames);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, live.Outcome);
        Assert.Contains("ThirdHopTests", live.TestClassNames);
        Assert.DoesNotContain("FourthHopTests", live.TestClassNames);
        Assert.Contains("ThirdHopTests", live.TestClassesByProject![Fixture.Project]);
        Assert.DoesNotContain("UnrelatedTests", live.TestClassNames);
        Assert.DoesNotContain("OtherTests", live.TestClassNames);
    }

    [Fact]
    public void LeafWithSingleConsumerSelectsOnlyThatConsumersClasses()
    {
        using var fixture = new Fixture();
        ArrangeCoverageChain(fixture);
        fixture.Write("src/Mcg.AgentOrchestrator.Core/Detached.cs", "public class Detached { }");
        fixture.Test("DetachedTests", "Detached");

        var live = AcceptanceImpactSelectionReader.ReadLive(fixture.Root, [Fixture.Source]).Selection;

        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, live.Outcome);
        Assert.Equal(["FirstTests"], live.TestClassNames);
        Assert.Contains("FirstTests", live.TestClassesByProject![Fixture.Project]);
        Assert.DoesNotContain("UnrelatedTests", live.TestClassNames);
        Assert.DoesNotContain("OtherTests", live.TestClassNames);
        Assert.DoesNotContain("DetachedTests", live.TestClassNames);
    }

    [Fact]
    public void FullyExploredReachPreservesSelection()
    {
        using var fixture = new Fixture();
        ArrangeCoverageChain(fixture);

        var baseline = BeforeWidening(fixture);
        var live = AcceptanceImpactSelectionReader.ReadLive(fixture.Root, [Fixture.Source]).Selection;

        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, baseline.Outcome);
        Assert.Equal(["FirstTests"], baseline.TestClassNames);
        Assert.Equal(baseline.Outcome, live.Outcome);
        Assert.Equal(baseline.TestClassNames, live.TestClassNames);
        var expected = Assert.Single(baseline.TestClassesByProject!);
        var actual = Assert.Single(live.TestClassesByProject!);
        Assert.Equal(expected.Key, actual.Key);
        Assert.Equal(expected.Value, actual.Value);
    }

    private static ReverseDependencyTestSelection BeforeWidening(Fixture fixture)
    {
        var root = fixture.Root;
        var routing = new ImpactReplayChangedSourceRouting(root);
        var files = LaneTestSourceRootResolver.SourceFiles(root, LaneTestSourceRootResolver.Resolve(root));
        var classes = AcceptanceTestClassSourceScanner.Scan(root, files);
        var sources = new ImpactReplayTestSourceIndex(files, routing.TestProjects, root);
        var guards = SourceReadingGuardTestClasses.Read(sources, classes, out var scans);
        return AcceptanceImpactSelectionReader.Read(root, [Fixture.Source], routing, sources, classes, guards,
            ChangedFileTestClassPathMapper.TestProjectDirectories(AcceptanceGateEngineSettings.Load(root)),
            bypassCache: false, scanFiles: scans, scanChanges: [Fixture.Source], scopeChangedTestsByProject: true).Selection;
    }

    private static void ArrangeCoverageChain(Fixture fixture)
    {
        fixture.Write("config/acceptance-manifest.json", """
            {
              "engine": { "laneTestSourceRoots": ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests"] },
              "checks": [
                { "name": "infra", "type": "dotnet-test", "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj" }
              ]
            }
            """);
        fixture.Write(Fixture.Source, "public class NewContract { }");
        fixture.Write("src/Mcg.AgentOrchestrator.Core/First.cs", "public class First { NewContract input; }");
        fixture.Write("src/Mcg.AgentOrchestrator.Core/UnrelatedShipping.cs", "public class UnrelatedShipping { }");
        fixture.Test("FirstTests", "First");
        fixture.Test("UnrelatedTests", "UnrelatedShipping");
        fixture.Test("OtherTests");
    }
}
