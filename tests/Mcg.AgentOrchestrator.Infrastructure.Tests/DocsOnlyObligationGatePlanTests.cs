using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

public sealed class DocsOnlyObligationGatePlanTests
{
    private const string CoreClass = "AgentHarnessDocsDriftTests";
    private const string OtherCoreClass = "Mcg.AgentOrchestrator.Core.Tests.OtherDocsTests";
    private const string UnrelatedCoreClass = "Mcg.AgentOrchestrator.Core.Tests.UnrelatedTests";
    private static readonly string[] DocsChange = ["docs/operator-runbook.md"];
    private static readonly GoalAcceptanceVerifier.AcceptanceManifest Manifest = new()
    {
        Checks =
        [
            new Check { Name = "diff check", Type = "command", Command = "git", Arguments = ["diff", "--check"] },
            new Check { Name = "core tests", Type = "dotnet-test", Project = CoreTestsProject, Runner = "mtp", Arguments = ["--verbosity", "minimal"] },
            new Check { Name = "cli tests", Type = "dotnet-test", Project = CliTestsProject, Runner = "mtp" }
        ]
    };

    [Fact]
    public void DocsOnlyCandidate_WithCoreObligationSelector_KeepsOnlyFilteredCoreCheckAndRecordsSelector()
    {
        var plan = BuildPlan(DocsChange, [CoreClass]);

        Assert.Equal(DotnetShardDisposition.DocsTreeOnlyCandidate, plan.DotnetShardDisposition);
        var check = Assert.Single(plan.Checks, item => item.Type == "dotnet-test");
        Assert.Equal("core tests", check.Name);
        Assert.Equal(CoreTestsProject, check.Project);
        Assert.Equal("mtp", check.Runner);
        Assert.Equal(new[] { "--verbosity", "minimal", "--filter", $"(FullyQualifiedName={CoreClass})" }, check.Arguments);
        Assert.Contains(plan.Checks, item => item.Type == "no-op" && item.Name == "docs-tree-only-candidate");

        var lanes = BuildLanePlan(plan);
        Assert.Equal("core tests", Assert.Single(lanes.Scheduled));
        using var json = JsonDocument.Parse(lanes.ToJson());
        var retained = Assert.Single(json.RootElement.GetProperty("obligationRetainedChecks").EnumerateArray());
        Assert.Equal("core tests", retained.GetProperty("checkName").GetString());
        Assert.Equal("gate-test-obligation-selector", retained.GetProperty("reason").GetString());
        Assert.Equal(CoreClass, Assert.Single(retained.GetProperty("selectors").EnumerateArray()).GetString());
    }

    [Fact]
    public void DocsOnlyCandidate_WithoutObligationSelectors_MatchesPriorPlan()
    {
        var withoutParameter = BuildPlan(DocsChange);
        var withoutSelectors = BuildPlan(DocsChange, []);

        AssertSameChecks(withoutParameter.Checks, withoutSelectors.Checks);
        Assert.Equal(DotnetShardDisposition.DocsTreeOnlyCandidate, withoutSelectors.DotnetShardDisposition);
        Assert.DoesNotContain(withoutSelectors.Checks, item => item.Type == "dotnet-test");
        var placeholder = Assert.Single(withoutSelectors.Checks, item => item.Type == "no-op");
        Assert.Equal("docs-tree-only-candidate", placeholder.Name);
        Assert.Equal("dotnet-shards=omitted", Assert.Single(placeholder.Arguments));
        AssertSameChecks(Manifest.Checks.Where(item => item.Type != "dotnet-test").ToArray(),
            withoutSelectors.Checks.Where(item => item.Type != "no-op").ToArray());
        AssertNoObligationObservation(withoutParameter);
        AssertNoObligationObservation(withoutSelectors);
    }

    [Fact]
    public void NonDocsCandidate_WithObligationSelector_MatchesPriorPlan()
    {
        string[] changed = ["src/Changed.cs"];
        var baseline = BuildPlan(changed);
        var plan = BuildPlan(changed, [CoreClass]);

        Assert.Equal(DotnetShardDisposition.RunDotnetShards, plan.DotnetShardDisposition);
        AssertSameChecks(Manifest.Checks, baseline.Checks);
        AssertSameChecks(baseline.Checks, plan.Checks);
        AssertNoObligationObservation(plan);
    }

    [Fact]
    public void KnownEmptyCandidate_CombinesObligatedClassesAndIgnoresUnresolvedSelectors()
    {
        const string methodSelector = OtherCoreClass + ".ReadsDocs";
        var plan = BuildPlan([], [methodSelector, CoreClass, CoreClass, "UnknownClass", "FullyQualifiedName~Invalid"]);

        Assert.Equal(DotnetShardDisposition.KnownEmptyCandidate, plan.DotnetShardDisposition);
        var core = Assert.Single(plan.Checks, item => item.Type == "dotnet-test");
        Assert.Equal(CoreTestsProject, core.Project);
        Assert.Equal($"(FullyQualifiedName={CoreClass}|FullyQualifiedName={OtherCoreClass})", core.Arguments[^1]);
        Assert.Contains(plan.Checks, item => item.Type == "no-op" && item.Name == "known-empty-candidate");
        var retained = Assert.Single(plan.ObligationRetainedChecks);
        Assert.Equal(new[] { CoreClass, methodSelector }, retained.Selectors);
        Assert.Equal(new[] { CoreClass, OtherCoreClass }, retained.Classes);
    }

    private static GoalAcceptanceVerifier.EffectiveGatePlan BuildPlan(IReadOnlyList<string> changed,
        IReadOnlyList<string>? selectors = null)
    {
        using var switches = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        return GoalAcceptanceVerifier.CreateEffectiveGatePlan(root, changed,
            new AcceptanceGateEngineSettings { EnforceStructuralCoverage = false }, Path.Combine(root, "project-home"),
            infrastructureLaneExpansion: new([], null), obligationSelectors: selectors,
            obligationProjectClasses: project =>
            {
                Assert.NotEmpty(selectors ?? []);
                Assert.DoesNotContain("src/Changed.cs", changed);
                return project == CoreTestsProject
                    ? [new(CoreClass, null), new(OtherCoreClass, null), new(UnrelatedCoreClass, null)]
                    : [new("Mcg.AgentOrchestrator.Infrastructure.Tests.UnrelatedCliTests", null)];
            },
            manifest: Manifest);
    }

    private static AcceptanceGateLanePlan BuildLanePlan(GoalAcceptanceVerifier.EffectiveGatePlan plan) =>
        AcceptanceGateLanePlanPublisher.Classify("attempt", plan.CandidateLanes, plan.InfrastructureTestLanes,
            plan.Manifest.Checks, plan.PolicyRequiredChecks, plan.PolicyShardPlan, plan.DotnetShardDisposition,
            plan.SemanticDeduplications, plan.Checks, plan.Checks, plan.Checks)
        .WithObligationRetainedChecks(plan.ObligationRetainedChecks, plan.Checks);

    private static void AssertNoObligationObservation(GoalAcceptanceVerifier.EffectiveGatePlan plan)
    {
        Assert.Empty(plan.ObligationRetainedChecks);
        using var json = JsonDocument.Parse(BuildLanePlan(plan).ToJson());
        Assert.False(json.RootElement.TryGetProperty("obligationRetainedChecks", out _));
    }

    private static void AssertSameChecks(IReadOnlyList<Check> expected, IReadOnlyList<Check> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var index = 0; index < expected.Count; index++)
        {
            Assert.Equal(expected[index].Name, actual[index].Name);
            Assert.Equal(expected[index].Type, actual[index].Type);
            Assert.Equal(expected[index].Project, actual[index].Project);
            Assert.Equal(expected[index].Arguments, actual[index].Arguments);
        }
    }
}
