using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each test owns its temporary checkout.
public sealed class AcceptanceHeavyFixtureBaselineSelectionTests : IDisposable
{
    private const string ResolverSource = "src/Mcg.AgentOrchestrator.App/Orchestration/LandingExecutor.MergeTrains.cs";
    private const string WorkspaceSource = "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.MergeTrains.cs";
    private const string OutsideSource = "src/Mcg.AgentOrchestrator.App/Program.cs";
    private const string SiblingSource = "src/Mcg.AgentOrchestrator.App/OrchestrationTools/Tool.cs";
    private const string TestDirectory = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string UnrelatedTest = "WidgetTests";
    private const string LaneName = "Balanced 1";
    private readonly DirectoryInfo _checkout = Directory.CreateTempSubdirectory("mcg-heavy-baseline-");

    public AcceptanceHeavyFixtureBaselineSelectionTests()
    {
        Write("src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Write(ResolverSource, "namespace FixtureApp; public class LandingExecutor { }");
        Write(WorkspaceSource, "namespace FixtureInfrastructure; public class Workspace { }");
        Write(OutsideSource, "namespace FixtureApp; public class Program { }");
        Write(SiblingSource, "namespace FixtureApp; public class Tool { }");
        Write("docs/guide.md", "# Guide");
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
        foreach (var name in HeavyFixtureBaselineTestData.MemberClasses.Append(UnrelatedTest))
            Write(TestPath(name), $$"""
                namespace FixtureTests;
                public class {{name}} { [Fact] public void ChecksBehavior() { } }
                """);
    }

    [Theory]
    [InlineData(ResolverSource)]
    [InlineData(WorkspaceSource)]
    [InlineData(@".\SRC\Mcg.AgentOrchestrator.App\.\Orchestration\LandingExecutor.MergeTrains.cs")]
    public void QualifyingSourceAddsAllBaselineMembers(string changedPath)
    {
        var input = AcceptanceImpactSelectionReader.ReadLive(_checkout.FullName, [changedPath]);

        Assert.NotEmpty(HeavyFixtureBaselineTestData.MemberClasses);
        Assert.All(HeavyFixtureBaselineTestData.MemberClasses, name => Assert.Contains(name, input.GuardClasses));
    }

    [Fact]
    public void QualifyingSourceAddsOnlyMembersInTheCandidateInventory()
    {
        var members = HeavyFixtureBaselineTestData.MemberClasses;
        var missing = members[0];
        File.Delete(Path.Combine(_checkout.FullName, TestPath(missing)));

        var input = AcceptanceImpactSelectionReader.ReadLive(_checkout.FullName, [ResolverSource]);

        Assert.DoesNotContain(input.Classes, test => test.FullName == Qualified(missing));
        Assert.DoesNotContain(missing, input.GuardClasses);
        Assert.All(members.Skip(1), name => Assert.Contains(name, input.GuardClasses));
    }

    [Theory]
    [InlineData(TestDirectory + "/" + UnrelatedTest + ".cs")]
    [InlineData("docs/guide.md")]
    [InlineData(OutsideSource)]
    [InlineData("src/Mcg.AgentOrchestrator.App/Orchestration/MergeTrainOwnChangeIdentityResolver.cs")]
    [InlineData("src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/Workspace.cs")]
    [InlineData(SiblingSource)]
    [InlineData("src/Mcg.AgentOrchestrator.App/Orchestration/obj/Generated.cs")]
    public void IneligibleChangesAddNoBaselineMembers(string changedPath)
    {
        var input = AcceptanceImpactSelectionReader.ReadLive(_checkout.FullName, [changedPath]);
        var qualifying = AcceptanceImpactSelectionReader.ReadLive(_checkout.FullName, [ResolverSource]);

        Assert.NotEmpty(HeavyFixtureBaselineTestData.MemberClasses);
        Assert.All(HeavyFixtureBaselineTestData.MemberClasses, name =>
        {
            Assert.Contains(input.Classes, test => test.FullName == Qualified(name));
            Assert.DoesNotContain(name, input.GuardClasses);
            Assert.Contains(name, qualifying.GuardClasses);
        });
    }

    [Fact]
    public void EnforceSessionRetainsAllBaselineMembersOutsideReverseDependencyReach()
    {
        string[] changedPaths = [ResolverSource];
        var input = AcceptanceImpactSelectionReader.ReadLive(_checkout.FullName, changedPaths);
        var members = HeavyFixtureBaselineTestData.MemberClasses;
        Assert.NotEmpty(members);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, input.Selection.Outcome);
        Assert.All(members, name => Assert.DoesNotContain(input.Selection.TestClassNames,
            selected => selected == name || selected == Qualified(name)));

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce,
            _checkout.FullName, changedPaths);
        var laneFilter = string.Join('|', members.Append(UnrelatedTest).Select(name => $"FullyQualifiedName={Qualified(name)}"));
        var lanes = session.Transform([new(LaneName, laneFilter)]);
        var observation = session.Observe(new AcceptanceGateLanePlan("1", "attempt", [LaneName], []));
        var record = Assert.IsType<AcceptanceSelectedExecutionRecord>(observation.SelectedExecution);

        Assert.True(record.Applied, record.FullGateReason);
        var filter = Assert.Single(lanes).Filter.Trim('(', ')').Split('|');
        var lane = Assert.Single(record.Lanes, lane => lane.Name == LaneName);
        Assert.Contains(Qualified(UnrelatedTest), lane.SkippedClasses);
        Assert.All(members.Select(Qualified), name =>
        {
            Assert.Contains($"FullyQualifiedName={name}", filter);
            Assert.Contains(name, lane.SelectedClasses);
            Assert.Contains(name, record.GuardClasses);
        });
    }

    private static string Qualified(string name) => $"FixtureTests.{name}";

    private static string TestPath(string name) => $"{TestDirectory}/{name}.cs";

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(_checkout.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose() => _checkout.Delete(recursive: true);
}

// Fixture names come from the declarations independently of the selector under test.
file static class HeavyFixtureBaselineTestData
{
    internal static IReadOnlyList<string> MemberClasses { get; } = HeavyFixtureGitLaunchBoundCheck.Baselines
        .SelectMany(baseline => baseline.Classes).Select(member => member.ClassName)
        .Distinct(StringComparer.Ordinal).ToArray();
}
