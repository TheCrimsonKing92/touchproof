using System.Collections.Concurrent;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each attempt owns its fixture and artifacts, and commands run through a fake.
public sealed class DocsOnlyObligationLiveGateTests
{
    private const string CheckName = "fixture tests";
    private const string ProjectPath = "tests/Fixture.Tests/Fixture.Tests.csproj";
    private const string Selector = "DocsDriftProbeTests";
    private const string ClassName = "Fixture.Tests.DocsDriftProbeTests";
    private const string Unmatched = "MissingDocsDriftTests";

    [Fact]
    public void DocsOnlyCandidate_BareClassSelector_PublishesFilteredRetainedCheck()
    {
        var (plan, calls) = RunGate([Selector]);

        AssertRetainedCheck(plan, calls);
        Assert.False(plan.TryGetProperty("obligationUnresolvedSelectors", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DocsOnlyCandidate_UnmatchedSelector_PublishesUnresolvedSelectorReason(bool alsoRetain)
    {
        var (plan, calls) = RunGate(alsoRetain ? [Selector, Unmatched] : [Unmatched]);

        var unresolved = Assert.Single(plan.GetProperty("obligationUnresolvedSelectors").EnumerateArray());
        Assert.Equal(Unmatched, unresolved.GetProperty("selector").GetString());
        Assert.Equal("no-inventoried-class-matches", unresolved.GetProperty("reason").GetString());
        Assert.Equal(ClassName, Assert.Single(unresolved.GetProperty("closestCandidateClassNames").EnumerateArray()).GetString());
        if (alsoRetain)
            AssertRetainedCheck(plan, calls);
        else
            AssertNoTestCheck(plan, calls);
    }

    [Fact]
    public void DocsOnlyCandidate_NoSelectors_PublishesNoObligationEntries()
    {
        var (plan, calls) = RunGate([]);

        AssertNoTestCheck(plan, calls);
        Assert.False(plan.TryGetProperty("obligationUnresolvedSelectors", out _));
    }

    private static void AssertRetainedCheck(JsonElement plan, string[][] calls)
    {
        Assert.Equal(CheckName, Assert.Single(plan.GetProperty("scheduled").EnumerateArray()).GetString());
        var retained = Assert.Single(plan.GetProperty("obligationRetainedChecks").EnumerateArray());
        Assert.Equal(CheckName, retained.GetProperty("checkName").GetString());
        Assert.Equal(ProjectPath, retained.GetProperty("project").GetString());
        Assert.Equal(Selector, Assert.Single(retained.GetProperty("selectors").EnumerateArray()).GetString());
        Assert.Equal(ClassName, Assert.Single(retained.GetProperty("classes").EnumerateArray()).GetString());

        Assert.Contains(calls, call => call.Take(3).SequenceEqual(["dotnet", "build", ProjectPath]));
        var testCall = Assert.Single(calls, call => call.Length > 1 && call[0] == "dotnet" &&
            Path.GetFileName(call[1]) == "Fixture.Tests.dll");
        Assert.Equal([ClassName], testCall.Zip(testCall.Skip(1))
            .Where(pair => pair.First == "--filter-class").Select(pair => pair.Second).ToArray());
    }

    private static void AssertNoTestCheck(JsonElement plan, string[][] calls)
    {
        Assert.Empty(plan.GetProperty("scheduled").EnumerateArray());
        Assert.False(plan.TryGetProperty("obligationRetainedChecks", out _));
        Assert.DoesNotContain(calls, call => call[0] == "dotnet");
    }

    private static (JsonElement Plan, string[][] Calls) RunGate(string[] selectors)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            WriteFixture(root);
            var kernel = new AgentOrchestratorKernel();
            var goal = kernel.CreateGoal("Update the fixture documentation");
            if (selectors.Length > 0)
            {
                kernel = GateTestObligationIntakeTests.Seed(kernel, goal, selectors);
                goal = kernel.GetGoal(goal.Id);
            }

            var resultsDirectory = Directory.CreateDirectory(Path.Combine(root, "results")).FullName;
            var options = SoloLandingGateExecutionOptions.ForParallel(
                new AcceptanceRunExecutionOptions(ResultsPrefix: Path.Combine(resultsDirectory, "fixture-gate")),
                goal, kernel.HumanInputRequests, ConductorAutonomyPolicy.Default);
            Assert.Equal(selectors, options.GateTestObligationSelectors ?? []);

            var calls = new ConcurrentQueue<string[]>();
            var verifier = new GoalAcceptanceVerifier(new GoalAcceptanceVerifierTestOverrides
            {
                BuildStorageRootForTests = new(Path.Combine(root, "build-storage"))
            }, (args, _, _, _) =>
            {
                calls.Enqueue(args);
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, string.Empty));
            });
            var result = AcceptanceExecutionRunner.RunAttempt(verifier, root, goal.Id, ["docs/operator.md"],
                stableSlotIndex: null, stableSlotLease: null, cancellationToken: default, executionOptions: options);

            Assert.True(result.Passed, result.OutputTail);
            Assert.Contains(calls, call => call.SequenceEqual(["git", "diff", "--check"]));
            Assert.NotNull(result.GateLanePlanPath);
            Assert.True(File.Exists(result.GateLanePlanPath), $"Missing gate lane plan '{result.GateLanePlanPath}'.");
            using var plan = JsonDocument.Parse(File.ReadAllText(result.GateLanePlanPath));
            return (plan.RootElement.Clone(), calls.ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteFixture(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "docs"));
        File.WriteAllText(Path.Combine(root, "docs", "operator.md"), "# Updated fixture documentation");
        var project = Path.Combine(root, ProjectPath);
        var projectDirectory = Path.GetDirectoryName(project)!;
        Directory.CreateDirectory(projectDirectory);
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <IsTestProject>true</IsTestProject>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(projectDirectory, Selector + ".cs"), """
            using Xunit;

            namespace Fixture.Tests;

            public sealed class DocsDriftProbeTests
            {
                [Fact]
                public void MatchesDocumentation() { }
            }
            """);
        Directory.CreateDirectory(Path.Combine(root, "config"));
        File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"), $$"""
            {
              "version": 1,
              "engine": {
                "mtpInvocations": [{
                  "project": "{{ProjectPath}}",
                  "executablePathTemplate": "bin/{projectName}/{configuration}/{projectName}{executableExtension}",
                  "arguments": ["{executable}", "--results-directory", "{resultsDirectory}", "--report-trx",
                    "--report-trx-filename", "{trxFileName}"]
                }]
              },
              "checks": [
                { "name": "git diff whitespace", "type": "command", "command": "git", "arguments": ["diff", "--check"] },
                { "name": "{{CheckName}}", "type": "dotnet-test", "runner": "mtp", "project": "{{ProjectPath}}",
                  "arguments": ["--verbosity", "minimal"] }
              ],
              "forbiddenChangedPathGlobs": []
            }
            """);
    }
}
