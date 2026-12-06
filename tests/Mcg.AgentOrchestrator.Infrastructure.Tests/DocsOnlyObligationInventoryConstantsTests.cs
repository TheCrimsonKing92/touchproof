using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

// Parallel-safe: each plan uses its own fixture directory and scoped policy switches.
public sealed class DocsOnlyObligationInventoryConstantsTests
{
    private const string FirstProject = "tests/Fixture.First.Tests/Fixture.First.Tests.csproj";
    private const string FirstSource = "tests/Fixture.First.Tests/FirstSharedCollectionTests.cs";
    private const string LinkedSource = "tests/Linked/FirstSharedCollectionTests.cs";
    private const string SecondProject = "tests/Fixture.Second.Tests/Fixture.Second.Tests.csproj";
    private const string SecondCheck = "second tests";
    private const string Selector = "ObligatedProbeTests";
    private const string ObligatedClass = "Fixture.Second.Tests.ObligatedProbeTests";
    private const string MissingSelector = "MissingProbeTests";

    [Fact]
    public void DedicatedProjectLaneRoot_IsPrunedFromSupportSources()
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            WriteFixture(root, "Shared", linkedSource: false, linkSupportConstant: false);
            var projectDirectories = new[] { FirstProject, SecondProject }
                .Select(project => Path.GetDirectoryName(Path.GetFullPath(project, root))!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var sources = LaneTestSourceRootResolver.SourceFiles(root,
                ["tests/Fixture.First.Tests", "tests/Fixture.Support"], projectDirectories);

            Assert.Equal(Path.GetFullPath("tests/Fixture.Support/FixtureCollections.cs", root), Assert.Single(sources));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DocsOnlyCandidate_SharedSupportCollectionConstant_SchedulesObligatedClassInOtherProject()
    {
        var plan = BuildPlan("Shared", [Selector]);

        AssertSecondProjectRetained(plan);
        Assert.Empty(plan.ObligationUnresolvedSelectors);
        var lanes = AcceptanceGateLanePlanPublisher.Classify("attempt", plan.CandidateLanes, plan.InfrastructureTestLanes,
                plan.Manifest.Checks, plan.PolicyRequiredChecks, plan.PolicyShardPlan, plan.DotnetShardDisposition,
                plan.SemanticDeduplications, plan.Checks, plan.Checks, plan.Checks)
            .WithObligationRetainedChecks(plan.ObligationRetainedChecks, plan.Checks, plan.ObligationUnresolvedSelectors);
        Assert.Equal(SecondCheck, Assert.Single(lanes.Scheduled));
        using var json = JsonDocument.Parse(lanes.ToJson());
        Assert.False(json.RootElement.TryGetProperty("obligationUnresolvedSelectors", out _));

        var firstProjectPlan = BuildPlan("Shared", ["FirstSharedCollectionTests"]);
        var firstCheck = Assert.Single(firstProjectPlan.Checks, item => item.Type == "dotnet-test");
        Assert.Equal(FirstProject, firstCheck.Project);
        Assert.Equal("(FullyQualifiedName=Fixture.First.Tests.FirstSharedCollectionTests)", firstCheck.Arguments[^1]);
        Assert.Empty(firstProjectPlan.ObligationUnresolvedSelectors);
    }

    [Fact]
    public void DocsOnlyCandidate_LinkedSupportConstant_SchedulesOtherProject()
    {
        var plan = BuildPlan("Shared", [Selector], linkSupportConstant: true);

        AssertSecondProjectRetained(plan);
        Assert.Empty(plan.ObligationUnresolvedSelectors);
    }

    [Fact]
    public void DocsOnlyCandidate_UnreadableProjectInventory_KeepsOtherProjectAndNamesFailedProject()
    {
        var plan = BuildPlan("Undefined", [Selector, MissingSelector]);

        AssertSecondProjectRetained(plan);
        var unresolved = Assert.Single(plan.ObligationUnresolvedSelectors);
        Assert.Equal(MissingSelector, unresolved.Selector);
        Assert.Equal("project-inventory-unavailable", unresolved.Reason);
        Assert.NotNull(unresolved.Detail);
        Assert.Contains(FirstProject, unresolved.Detail);
        Assert.Contains("Cannot resolve test collection on 'Fixture.First.Tests.FirstSharedCollectionTests'.", unresolved.Detail);
        Assert.DoesNotContain(SecondProject, unresolved.Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DocsOnlyCandidate_LockedLaneSource_KeepsOtherProject(bool linkedSource)
    {
        var plan = BuildPlan("Shared", [Selector, MissingSelector], lockFirstSource: true, linkedSource: linkedSource);

        AssertSecondProjectRetained(plan);
        var unresolved = Assert.Single(plan.ObligationUnresolvedSelectors);
        Assert.Equal(MissingSelector, unresolved.Selector);
        Assert.Equal("project-inventory-unavailable", unresolved.Reason);
        Assert.NotNull(unresolved.Detail);
        Assert.StartsWith($"{FirstProject}: IOException:", unresolved.Detail);
        Assert.DoesNotContain(SecondProject, unresolved.Detail);
    }

    [Fact]
    public void DocsOnlyCandidate_MalformedProject_KeepsOtherProjectAndValidatesSelectors()
    {
        const string malformedSelector = "FullyQualifiedName~ObligatedProbeTests";
        var plan = BuildPlan("Shared", [Selector, MissingSelector, malformedSelector], firstProjectXml: "<Project>");

        AssertSecondProjectRetained(plan);
        Assert.Collection(plan.ObligationUnresolvedSelectors,
            unresolved =>
            {
                Assert.Equal(MissingSelector, unresolved.Selector);
                Assert.Equal("project-inventory-unavailable", unresolved.Reason);
                Assert.NotNull(unresolved.Detail);
                Assert.StartsWith($"{FirstProject}: XmlException:", unresolved.Detail);
                Assert.DoesNotContain(SecondProject, unresolved.Detail);
            },
            unresolved =>
            {
                Assert.Equal(malformedSelector, unresolved.Selector);
                Assert.Equal("no-inventoried-class-matches", unresolved.Reason);
                Assert.Null(unresolved.Detail);
            });
    }

    private static void AssertSecondProjectRetained(GoalAcceptanceVerifier.EffectiveGatePlan plan)
    {
        Assert.Equal(DotnetShardDisposition.DocsTreeOnlyCandidate, plan.DotnetShardDisposition);
        var check = Assert.Single(plan.Checks, item => item.Type == "dotnet-test");
        Assert.Equal(SecondCheck, check.Name);
        Assert.Equal(SecondProject, check.Project);
        Assert.Equal(new[] { "--filter", $"(FullyQualifiedName={ObligatedClass})" }, check.Arguments);
        var retained = Assert.Single(plan.ObligationRetainedChecks);
        Assert.Equal(Selector, Assert.Single(retained.Selectors));
        Assert.Equal(ObligatedClass, Assert.Single(retained.Classes));
    }

    private static GoalAcceptanceVerifier.EffectiveGatePlan BuildPlan(string collectionMember, string[] selectors,
        string? firstProjectXml = null, bool lockFirstSource = false, bool linkedSource = false, bool linkSupportConstant = false)
    {
        using var switches = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            WriteFixture(root, collectionMember, linkedSource, linkSupportConstant);
            if (firstProjectXml is not null) File.WriteAllText(Path.Combine(root, FirstProject), firstProjectXml);
            using var lockedSource = lockFirstSource
                ? File.Open(Path.Combine(root, linkedSource ? LinkedSource : FirstSource), FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                : null;
            var manifest = new GoalAcceptanceVerifier.AcceptanceManifest
            {
                Checks =
                [
                    new Check { Name = "diff check", Type = "command", Command = "git", Arguments = ["diff", "--check"] },
                    new Check { Name = "first tests", Type = "dotnet-test", Project = FirstProject, Runner = "mtp" },
                    new Check { Name = SecondCheck, Type = "dotnet-test", Project = SecondProject, Runner = "mtp" }
                ]
            };
            var projectHome = Path.Combine(root, "project-home");
            var changes = new[] { "docs/operator-runbook.md" };
            var settings = AcceptanceGateEngineSettings.Load(root, projectHome);
            Assert.NotNull(settings.BalancedLanePool);
            var plan = GoalAcceptanceVerifier.CreateEffectiveGatePlan(root, changes, settings, projectHome,
                balanceFocusedSelection: true, obligationSelectors: selectors, manifest: manifest);
            if (lockFirstSource)
                Assert.NotEmpty(GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(root, changes, projectHome));
            return plan;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteFixture(string root, string collectionMember, bool linkedSource, bool linkSupportConstant)
    {
        Write("config/acceptance-manifest.json", """
            {
              "version": 1,
              "engine": {
                "laneTestSourceRoots": ["tests"],
                "balancedLanePool": { "laneCount": 1 },
                "enforceStructuralCoverage": false
              },
              "checks": [],
              "forbiddenChangedPathGlobs": []
            }
            """);
        Write("tests/Fixture.Support/Fixture.Support.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Write("tests/Fixture.Support/FixtureCollections.cs", """
            public static class FixtureCollections
            {
                public const string Shared = "fixture collection";
            }
            """);
        var compileInclude = linkedSource ? """<Compile Include="../Linked/FirstSharedCollectionTests.cs" Link="FirstSharedCollectionTests.cs" />""" : "";
        const string supportReference = """<ProjectReference Include="../Fixture.Support/Fixture.Support.csproj" />""";
        var firstSupport = linkSupportConstant
            ? """<Compile Include="../Fixture.Support/FixtureCollections.cs" Link="FixtureCollections.cs" />"""
            : supportReference;
        Write(FirstProject, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup>
                {{firstSupport}}
                {{compileInclude}}
              </ItemGroup>
            </Project>
            """);
        Write(linkedSource ? LinkedSource : FirstSource, $$"""
            using Xunit;

            namespace Fixture.First.Tests;

            [Xunit.Collection(FixtureCollections.{{collectionMember}})]
            public sealed class FirstSharedCollectionTests
            {
                [Fact]
                public void Probe() { }
            }
            """);
        Write(SecondProject, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>
              <ItemGroup>{{supportReference}}</ItemGroup>
            </Project>
            """);
        Write("tests/Fixture.Second.Tests/ObligatedProbeTests.cs", """
            using Xunit;

            namespace Fixture.Second.Tests;

            [Xunit.Collection(FixtureCollections.Shared)]
            public sealed class ObligatedProbeTests
            {
                [Fact]
                public void Probe() { }
            }
            """);
        Write("tests/Fixture.Second.Tests/UnrelatedProbeTests.cs", """
            using Xunit;

            namespace Fixture.Second.Tests;

            public sealed class UnrelatedProbeTests
            {
                [Fact]
                public void Probe() { }
            }
            """);

        void Write(string relativePath, string content)
        {
            var path = Path.Combine(root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }
}
