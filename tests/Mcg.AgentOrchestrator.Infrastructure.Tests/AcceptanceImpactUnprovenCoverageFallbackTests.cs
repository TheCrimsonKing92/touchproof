using System.Text.Json;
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
        var input = AcceptanceImpactSelectionReader.ReadLive(fixture.Root, [Fixture.Source]);
        var live = input.Selection;
        var evidence = Assert.IsType<UnprovenCoverageWideningEvidence>(input.UnprovenCoverageWidening);
        Assert.Equal(["Second"], evidence.BoundaryTypeNames);
        Assert.Equal(["ThirdHopTests"], evidence.AddedClassNames);
        Assert.Equal(evidence.AddedClassNames.Count, evidence.AddedClassCount);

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

        var input = AcceptanceImpactSelectionReader.ReadLive(fixture.Root, [Fixture.Source]);
        var live = input.Selection;
        var evidence = Assert.IsType<UnprovenCoverageWideningEvidence>(input.UnprovenCoverageWidening);
        // FirstTests references the sole consumer and is already in base selection.
        Assert.Empty(evidence.AddedClassNames);
        Assert.Equal(0, evidence.AddedClassCount);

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

        var baseline = BeforeWidening(fixture, out var sources);
        var input = AcceptanceImpactSelectionReader.ReadLive(fixture.Root, [Fixture.Source]);
        var live = input.Selection;
        var evidence = Assert.IsType<UnprovenCoverageWideningEvidence>(input.UnprovenCoverageWidening);
        Assert.Empty(evidence.BoundaryTypeNames);
        Assert.Empty(evidence.AddedClassNames);
        Assert.Equal(0, evidence.AddedClassCount);

        var compatible = UnprovenCoverageClassWidening.WidenLiveSelection(
            input.Classes, sources, [Fixture.Source], baseline, null);
        Assert.Equal(["FirstTests"], compatible.TestClassNames);
        var project = Assert.Single(compatible.TestClassesByProject!);
        Assert.Equal(Fixture.Project, project.Key);
        Assert.Equal(["FirstTests"], project.Value);

        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, baseline.Outcome);
        Assert.Equal(["FirstTests"], baseline.TestClassNames);
        Assert.Equal(baseline.Outcome, live.Outcome);
        Assert.Equal(baseline.TestClassNames, live.TestClassNames);
        var expected = Assert.Single(baseline.TestClassesByProject!);
        var actual = Assert.Single(live.TestClassesByProject!);
        Assert.Equal(Fixture.Project, actual.Key);
        Assert.Equal(["FirstTests"], actual.Value);
        Assert.Equal(expected.Key, actual.Key);
        Assert.Equal(expected.Value, actual.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SelectedExecutionSerializesWideningOnlyWhenInvoked(bool invoked)
    {
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce,
            "in-memory candidate", AcceptanceSelectedExecutionFixture.Changes,
            read: (_, _) => new(ReverseDependencyTestSelection.Resolved(["A", "Candidate.CliReached"]),
                AcceptanceSelectedExecutionFixture.Classes, ["Candidate.Guard"],
                UnprovenCoverageWidening: invoked ? new(["Second"], ["A"]) : null));

        var observation = AcceptanceSelectedExecutionProjectFixture.Observe(session);
        using var json = JsonDocument.Parse(observation.ToJson());
        var record = json.RootElement.GetProperty("selectedExecution");
        if (!invoked)
        {
            Assert.False(record.TryGetProperty("unprovenCoverageWidening", out _));
            return;
        }

        var widening = record.GetProperty("unprovenCoverageWidening");
        Assert.Equal("Second", Assert.Single(widening.GetProperty("boundaryTypeNames").EnumerateArray()).GetString());
        Assert.Equal("A", Assert.Single(widening.GetProperty("addedClassNames").EnumerateArray()).GetString());
        Assert.Equal(1, widening.GetProperty("addedClassCount").GetInt32());
    }

    private static ReverseDependencyTestSelection BeforeWidening(Fixture fixture) => BeforeWidening(fixture, out _);

    private static ReverseDependencyTestSelection BeforeWidening(Fixture fixture, out ImpactReplayTestSourceIndex sources)
    {
        var root = fixture.Root;
        var routing = new ImpactReplayChangedSourceRouting(root);
        var files = LaneTestSourceRootResolver.SourceFiles(root, LaneTestSourceRootResolver.Resolve(root));
        var classes = AcceptanceTestClassSourceScanner.Scan(root, files);
        sources = new ImpactReplayTestSourceIndex(files, routing.TestProjects, root);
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
