using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Each case owns its checkout and timing receipts.
[LiveTreeStructural]
public sealed class LaunchBudgetCallPathSelectionTests : IDisposable
{
    private const string Probe = "src/Mcg.AgentOrchestrator.App/Orchestration/UnrelatedOrchestrationProbe.cs";
    private const string Tests = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
    private static readonly string[] Budgets = LaunchBudgetGuardClasses.Entries.Select(entry => entry.TestClass).ToArray();
    private static readonly string[] Guards = Budgets.Concat(HeavyFixtureBaselineGuardClasses.MemberClasses).ToArray();
    private readonly DirectoryInfo _checkout = Directory.CreateTempSubdirectory("mcg-call-paths-");

    [Fact]
    public void UnrelatedOrchestrationFileForcesNoMeasuredClasses()
    {
        Write("src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Write(Probe, "namespace FixtureApp; public class UnrelatedOrchestrationProbe { }");
        Write(Tests + "/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", """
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
        foreach (var name in Guards)
            Write($"{Tests}/{name}.cs", $$"""
                namespace FixtureTests;
                public class {{name}} { [Fact] public void ChecksBehavior() { } }
                """);

        var input = AcceptanceImpactSelectionReader.ReadLive(_checkout.FullName, [Probe]);

        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, input.Selection.Outcome);
        Assert.All(Guards, name =>
        {
            Assert.Contains(input.Classes, test => test.FullName == $"FixtureTests.{name}");
            Assert.DoesNotContain(name, input.Selection.TestClassNames);
            Assert.DoesNotContain($"FixtureTests.{name}", input.Selection.TestClassNames);
            Assert.DoesNotContain(name, input.GuardClasses);
        });
    }

    [Fact]
    public void Goal52a3a67cStillSelectsLandingRepairAndTerminalSweep()
    {
        string[] diff =
        [
            "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs",
            "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorTickStepLedger.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/CandidateManifestIdentityMemo.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.CandidateIdentity.cs"
        ];
        var inventory = Budgets.Select(name => new AcceptanceTestClassDescriptor($"FixtureTests.{name}", null)).ToArray();

        Assert.Equal(new[] { nameof(MultiRepositoryLandingRepairLaunchBudgetTests), nameof(CliCommandTestsTerminalSweepColdFacts) },
            LaunchBudgetGuardClasses.Select(diff, inventory));
    }

    [Fact]
    public void EveryDeclarationNamesExistingShippingFiles()
    {
        var root = VerifiedRepositoryRoot.Find();
        var inventory = Budgets.Select(name => new AcceptanceTestClassDescriptor(name, null)).ToArray();
        foreach (var (name, paths) in GuardClassCallPaths.LaunchBudget)
            Assert.Contains(name, LaunchBudgetGuardClasses.Select(paths, inventory));
        Assert.Equal(5, Budgets.Length);
        Assert.NotEmpty(HeavyFixtureBaselineGuardClasses.MemberClasses);
        Assert.Equal(Budgets.Order(), GuardClassCallPaths.LaunchBudget.Keys.Order());
        foreach (var files in GuardClassCallPaths.LaunchBudget.Values.Append(GuardClassCallPaths.HeavyFixtureGroup))
        {
            Assert.NotEmpty(files);
            Assert.DoesNotContain(Probe, files, StringComparer.OrdinalIgnoreCase);
            Assert.All(files, path => Assert.True(File.Exists(Path.Combine(root, path)), path));
        }
    }

    [Fact]
    public void FullVerificationKeepsEveryMeasuredClass()
    {
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce,
            _checkout.FullName, changedFiles: null);
        var filter = string.Join('|', Guards.Select(name => $"FullyQualifiedName=FixtureTests.{name}"));
        var lane = Assert.Single(session.Transform([new("Balanced 1", filter)]));

        Assert.Equal(filter, lane.Filter);
        Assert.All(Guards, name => Assert.Contains($"FullyQualifiedName=FixtureTests.{name}", lane.Filter.Split('|')));
    }

    [Theory]
    [InlineData(4357, false, false, true, false, "complete census")]
    [InlineData(4357, true, false, false, true, "missing rows")]
    [InlineData(4357, false, true, false, false, "malformed")]
    [InlineData(4358, false, false, false, false, "above 75% bound")]
    public void FullVerificationEnforcesBound(int launches, bool incomplete, bool malformed,
        bool passed, bool advisory, string reason)
    {
        var rows = HeavyFixtureGitLaunchReductionTests.Rows().Skip(incomplete ? 1 : 0).ToArray();
        var path = Path.Combine(_checkout.FullName, "lane.trx");
        new XDocument(new XElement("TestRun", new XElement("Results", rows.Select((row, index) =>
            new XElement("UnitTestResult", new XAttribute("testId", index), new XAttribute("testName", row),
                new XAttribute("outcome", "Passed")))))).Save(path);
        var sidecar = LaneSlotTimingReader.PathFor(path);
        File.WriteAllLines(sidecar, rows.Select((row, index) => JsonSerializer.Serialize(new
        {
            test_name = row[..row.IndexOf('(')], git_launches = index == 0 ? launches : 0, slot_count = 0
        })));
        if (malformed) File.AppendAllText(sidecar, "{" + Environment.NewLine);

        var check = new AcceptanceCheckResult("lane", true, 0, null, TestResultPaths: [path]);
        var result = Assert.IsType<AcceptanceCheckResult>(HeavyFixtureGitLaunchBoundCheck.Evaluate([check]));

        Assert.Equal(passed, result.Passed);
        Assert.Equal(advisory ? (int?)null : passed ? 0 : 1, result.ExitCode);
        Assert.Equal(advisory, result.Advisory);
        Assert.StartsWith($"status={(advisory ? "skipped" : passed ? "passed" : "failed")};", result.ResultSummary);
        Assert.Contains(reason, result.ResultSummary);
    }

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(_checkout.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose() => _checkout.Delete(recursive: true);
}
