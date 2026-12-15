using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: all source reads use the test's own temporary fixture.
public sealed class MessageTextLedgerGuardSelectionTests
{
    private const string CensusClass = nameof(MessageTextControlSiteLedgerTests);
    private const string ProbePath = "src/Mcg.AgentOrchestrator.Core/UnledgeredMessageProbe.cs";
    private const string ProbeBefore = """
        public class UnledgeredMessageProbe
        {
            public bool Matches(System.Exception error) => false;
        }
        """;
    private const string ProbeAfter = """
        public class UnledgeredMessageProbe
        {
            public bool Matches(System.Exception error) => error.Message.Contains("needle");
        }
        """;

    [Fact]
    public void PreTesterSelectionIncludesCensusForUnledgeredMessageContains()
    {
        using var fixture = new PreTesterCoupledClassSelectionsTests.Fixture();
        fixture.Test(CensusClass, prefix: "[LiveTreeStructural]");
        fixture.Write(ProbePath, ProbeBefore);
        fixture.Write(ProbePath, ProbeAfter);
        var progress = new List<string>();

        var selection = PreTesterGuardSelections.Create(new(), fixture.Root, [ProbePath], "fixture-base",
            progress.Add, fixture.Settings,
            structuralPathReader: (_, _) => [],
            reverseDependencySelector: (_, _) => new(true, []),
            structuralEditDiffReader: (_, _, _) => new Dictionary<string, string>());

        Assert.Contains(selection.Selections, entry => entry.TestClass == CensusClass);
        Assert.DoesNotContain(progress, line => line.Contains(
            $"class={CensusClass} kind=live-tree-structural", StringComparison.Ordinal));
    }

    [Fact]
    public void GateSelectsMarkedCensusForUnledgeredMessageContains()
    {
        var censusType = typeof(MessageTextControlSiteLedgerTests);
        Assert.True(censusType.IsDefined(typeof(LiveTreeStructuralAttribute), inherit: false));
        var censusFullName = censusType.FullName!;

        using var fixture = new PreTesterCoupledClassSelectionsTests.Fixture();
        fixture.Write("config/acceptance-manifest.json", """
            {
              "engine": { "laneTestSourceRoots": ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests"] },
              "checks": [{ "name": "infra", "type": "dotnet-test",
                "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj" }]
            }
            """);
        const string censusPath = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/" + CensusClass + ".cs";
        var markedCensus = $$"""
            namespace Mcg.AgentOrchestrator.Infrastructure.Tests;
            [LiveTreeStructural]
            public sealed class {{CensusClass}}
            {
                [Fact] public void CandidateSourceTreeStaysWithinLedger() { }
            }
            """;
        fixture.Write(censusPath, markedCensus);
        fixture.Write(ProbePath, ProbeBefore);
        fixture.Write(ProbePath, ProbeAfter);

        var marked = AcceptanceImpactSelectionReader.ReadLive(fixture.Root, [ProbePath]);
        Assert.Contains(censusFullName, marked.GuardClasses);

        fixture.Write(censusPath, markedCensus.Replace("[LiveTreeStructural]", "", StringComparison.Ordinal));
        var unmarked = AcceptanceImpactSelectionReader.ReadLive(fixture.Root, [ProbePath]);
        Assert.Contains(unmarked.Classes, entry => entry.FullName == censusFullName);
        Assert.DoesNotContain(censusFullName, unmarked.GuardClasses);
    }
}
