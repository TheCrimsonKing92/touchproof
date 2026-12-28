using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each test owns its temporary checkout.
public sealed class AcceptanceLaunchBudgetGuardSelectionTests : IDisposable
{
    private const string ShippingSource = "src/Mcg.AgentOrchestrator.App/Orchestration/MultiRepositoryLandingRepair.cs";
    private const string TestDirectory = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string UnrelatedTest = "WidgetTests";
    private const string LandingRepairGuard = nameof(MultiRepositoryLandingRepairLaunchBudgetTests);
    private const string LaneName = "Balanced 1";
    private static readonly string[] GuardNames =
    [
        LandingRepairGuard,
        nameof(HeavyFixtureGitLaunchReductionTests),
        nameof(MergeTrainWorkspaceGitLaunchBudgetTests),
        nameof(GoalWorktreeEnsureLaunchBudgetTests)
    ];
    private readonly DirectoryInfo _checkout = Directory.CreateTempSubdirectory("mcg-launch-budget-");

    public AcceptanceLaunchBudgetGuardSelectionTests()
    {
        Write("src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Write("src/Widget/Widget.cs", "namespace Widget; public class Widget { }");
        Write(ShippingSource, "namespace FixtureApp; public class MultiRepositoryLandingRepair { }");
        Write(TestDirectory + "/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="../../src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj" />
              </ItemGroup>
            </Project>
            """);
        Write("config/acceptance-manifest.json", """
            {
              "engine": { "laneTestSourceRoots": ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests"] },
              "checks": [{ "name": "Infrastructure tests", "type": "dotnet-test",
                "project": "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj" }]
            }
            """);
        foreach (var name in GuardNames.Append(UnrelatedTest))
            Write($"{TestDirectory}/{name}.cs", $$"""
                namespace FixtureTests;
                public class {{name}} { [Fact] public void ChecksBehavior() { } }
                """);
    }

    [Theory]
    [InlineData(ShippingSource)]
    [InlineData(@".\SRC\Mcg.AgentOrchestrator.App\.\Orchestration\MultiRepositoryLandingRepair.cs")]
    public void LandingRepairChangeAddsOnlyLandingRepairGuard(string changedPath)
    {
        var input = AcceptanceImpactSelectionReader.ReadLive(_checkout.FullName, [changedPath]);

        Assert.Contains(LandingRepairGuard, input.GuardClasses);
        Assert.All(GuardNames.Skip(1), name => Assert.DoesNotContain(name, input.GuardClasses));
    }

    [Theory]
    [InlineData(TestDirectory + "/" + UnrelatedTest + ".cs")]
    [InlineData("docs/guide.md")]
    [InlineData("src/Widget/Widget.cs")]
    [InlineData("src/Widget/obj/Generated.fs")]
    [InlineData("src/Widget/Widget.csproj")]
    public void UnrelatedChangesAddNoLaunchBudgetGuard(string changedPath)
    {
        var input = AcceptanceImpactSelectionReader.ReadLive(_checkout.FullName, [changedPath]);

        Assert.All(GuardNames, name =>
        {
            Assert.Contains(input.Classes, test => test.FullName == Qualified(name));
            Assert.DoesNotContain(name, input.GuardClasses);
        });
    }

    [Fact]
    public void EnforceSessionRetainsLaunchBudgetGuardOutsideReverseDependencyReach()
    {
        string[] changedPaths = [ShippingSource];
        var input = AcceptanceImpactSelectionReader.ReadLive(_checkout.FullName, changedPaths);
        var guard = Qualified(LandingRepairGuard);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, input.Selection.Outcome);
        Assert.DoesNotContain(input.Selection.TestClassNames, name => name == LandingRepairGuard || name == guard);

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce,
            _checkout.FullName, changedPaths);
        var laneFilter = string.Join('|', GuardNames.Append(UnrelatedTest).Select(name => $"FullyQualifiedName={Qualified(name)}"));
        var lanes = session.Transform([new(LaneName, laneFilter)]);
        var observation = session.Observe(new AcceptanceGateLanePlan("1", "attempt", [LaneName], []));
        var record = Assert.IsType<AcceptanceSelectedExecutionRecord>(observation.SelectedExecution);

        Assert.True(record.Applied, record.FullGateReason);
        Assert.Contains($"FullyQualifiedName={guard}", Assert.Single(lanes).Filter);
        var lane = Assert.Single(record.Lanes, lane => lane.Name == LaneName);
        Assert.Contains(guard, lane.SelectedClasses);
        Assert.Contains(Qualified(UnrelatedTest), lane.SkippedClasses);
        Assert.Contains(guard, record.GuardClasses);
    }

    private static string Qualified(string name) => $"FixtureTests.{name}";

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(_checkout.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose() => _checkout.Delete(recursive: true);
}
