using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AcceptancePolicyShardPlannerTests
{
    private const string AppEvidence =
        "changed projects: App; dependency closure: App, Infrastructure.Acceptance.Tests, Infrastructure.Cli.Tests, " +
        "Infrastructure.Conductor.Tests, Infrastructure.OwnerConsole.Tests, " +
        "Infrastructure.ProviderEnvironment.Tests, Infrastructure.StorageRetention.Tests, Infrastructure.Tests, TestSupport";

    [Fact]
    public void BuildPolicyShardPlan_PreservesFullShardReasonsAndPrecedence()
    {
        var variables = new Dictionary<string, string?>();
        using var policyScope = AcceptanceShardPolicySwitches.Use(new(ReadVariable: variables.GetValueOrDefault));
        var previousFullShards = variables.GetValueOrDefault("MCG_ACCEPTANCE_FULL_SHARDS");
        var previousChangeScoped = variables.GetValueOrDefault("MCG_ACCEPTANCE_CHANGE_SCOPED");
        try
        {
            variables["MCG_ACCEPTANCE_FULL_SHARDS"] = "1";
            variables["MCG_ACCEPTANCE_CHANGE_SCOPED"] = "0";
            Assert.Equal(
                $"MCG_ACCEPTANCE_FULL_SHARDS=1; {AppEvidence}",
                AcceptancePolicyShardPlanner.BuildPolicyShardPlan(
                    ["src/Mcg.AgentOrchestrator.App/Cli/ConsoleViews.cs"]).Evidence);

            variables["MCG_ACCEPTANCE_FULL_SHARDS"] = null;
            Assert.Equal(
                $"MCG_ACCEPTANCE_CHANGE_SCOPED disabled; {AppEvidence}",
                AcceptancePolicyShardPlanner.BuildPolicyShardPlan(
                    ["src/Mcg.AgentOrchestrator.App/Cli/ConsoleViews.cs"]).Evidence);

            variables["MCG_ACCEPTANCE_CHANGE_SCOPED"] = "1";
            Assert.Equal(
                "build-system file changed: src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj; " +
                "changed projects: Core; dependency closure: App, Core, Core.Tests, Execution, " +
                "Infrastructure, Infrastructure.Acceptance.Tests, Infrastructure.Cli.Tests, Infrastructure.Conductor.Tests, " +
                "Infrastructure.Execution.Tests, Infrastructure.OwnerConsole.Tests, " +
                "Infrastructure.ProviderEnvironment.Tests, Infrastructure.Providers, Infrastructure.StorageRetention.Tests, Infrastructure.Tests, TestSupport",
                AcceptancePolicyShardPlanner.BuildPolicyShardPlan(
                    ["src/Mcg.AgentOrchestrator.Core/Mcg.AgentOrchestrator.Core.csproj"]).Evidence);
            Assert.Equal(
                "script changed: scripts/Invoke-IsolatedDotnet.ps1; changed projects: (none); dependency closure: (none)",
                AcceptancePolicyShardPlanner.BuildPolicyShardPlan(
                    ["scripts/Invoke-IsolatedDotnet.ps1"]).Evidence);
            Assert.Equal(
                "changed files did not map to a known project; changed projects: (none); dependency closure: (none)",
                AcceptancePolicyShardPlanner.BuildPolicyShardPlan(
                    ["src/Mcg.AgentOrchestrator.Dashboard/Foo.cs"]).Evidence);
        }
        finally
        {
            variables["MCG_ACCEPTANCE_FULL_SHARDS"] = previousFullShards;
            variables["MCG_ACCEPTANCE_CHANGE_SCOPED"] = previousChangeScoped;
        }
    }

    [Fact]
    public void BuildPolicyShardPlan_PreservesEvidenceAndClosureOrdering()
    {
        var variables = new Dictionary<string, string?>();
        using var policyScope = AcceptanceShardPolicySwitches.Use(new(ReadVariable: variables.GetValueOrDefault));
        var previousFullShards = variables.GetValueOrDefault("MCG_ACCEPTANCE_FULL_SHARDS");
        var previousChangeScoped = variables.GetValueOrDefault("MCG_ACCEPTANCE_CHANGE_SCOPED");
        try
        {
            variables["MCG_ACCEPTANCE_FULL_SHARDS"] = null;
            variables["MCG_ACCEPTANCE_CHANGE_SCOPED"] = "1";

            var plan = AcceptancePolicyShardPlanner.BuildPolicyShardPlan(
                ["src/Mcg.AgentOrchestrator.App/Cli/ConsoleViews.cs"]);

            Assert.Equal(AppEvidence, plan.Evidence);
            Assert.Equal(
                "changed projects: (none); dependency closure: (none)",
                AcceptancePolicyShardPlanner.BuildPolicyShardEvidence(
                    [],
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
        }
        finally
        {
            variables["MCG_ACCEPTANCE_FULL_SHARDS"] = previousFullShards;
            variables["MCG_ACCEPTANCE_CHANGE_SCOPED"] = previousChangeScoped;
        }
    }

    [Fact]
    public void AddPolicyShardReceiptResults_PreservesCompleteSkipReceipt()
    {
        var plan = PolicyShardPlan.Scoped(
            AppEvidence,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                AcceptancePolicyShardPlanner.AppProject
            });
        var manifestChecks = new[]
        {
            new GoalAcceptanceVerifier.AcceptanceManifestCheck
            {
                Name = "core tests",
                Type = "dotnet-test",
                Project = AcceptancePolicyShardPlanner.CoreTestsProject
            }
        };
        var results = new List<AcceptanceCheckResult>();

        AcceptancePolicyShardPlanner.AddPolicyShardReceiptResults(
            results,
            manifestChecks,
            [],
            plan);

        var receipt = Assert.Single(results);
        Assert.Equal(
            $"skipped: no changed file in dependency closure; shard project: Core.Tests; {AppEvidence}",
            receipt.ResultSummary);
    }

    [Fact]
    public void AddPolicyShardReceiptResults_RecordsStructuredCovererWithoutChangingSummary()
    {
        var plan = PolicyShardPlan.Scoped(
            AppEvidence,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                AcceptancePolicyShardPlanner.CoreTestsProject
            });
        var full = new GoalAcceptanceVerifier.AcceptanceManifestCheck
        {
            Name = "core tests",
            Type = "dotnet-test",
            Project = AcceptancePolicyShardPlanner.CoreTestsProject
        };
        var focused = new GoalAcceptanceVerifier.AcceptanceManifestCheck
        {
            Name = "focused core tests",
            Type = "dotnet-test",
            Project = AcceptancePolicyShardPlanner.CoreTestsProject,
            Arguments = ["--filter", "FullyQualifiedName~Example"]
        };
        var results = new List<AcceptanceCheckResult>
        {
            new(focused.Name, false, 1, "failed")
        };

        AcceptancePolicyShardPlanner.AddPolicyShardReceiptResults(results, [full], [focused], plan);

        var receipt = Assert.Single(results, result => result.Name == full.Name);
        Assert.Equal($"covered by: {focused.Name}; changed file in dependency closure; {AppEvidence}", receipt.ResultSummary);
        Assert.Equal([focused.Name], receipt.CoveredBy);
    }

    [Fact]
    public void EnvironmentFlags_PreserveTruthTables()
    {
        var variables = new Dictionary<string, string?>();
        using var policyScope = AcceptanceShardPolicySwitches.Use(new(ReadVariable: variables.GetValueOrDefault));
        var previousFullShards = variables.GetValueOrDefault("MCG_ACCEPTANCE_FULL_SHARDS");
        var previousChangeScoped = variables.GetValueOrDefault("MCG_ACCEPTANCE_CHANGE_SCOPED");
        try
        {
            foreach (var enabled in new string?[] { null, "", " ", "1", "true", "yes", "on" })
            {
                variables["MCG_ACCEPTANCE_CHANGE_SCOPED"] = enabled;
                Assert.True(AcceptancePolicyShardPlanner.ChangeScopedAcceptanceEnabled());
            }

            foreach (var disabled in new[] { "0", "false", "no", "off" })
            {
                variables["MCG_ACCEPTANCE_CHANGE_SCOPED"] = disabled;
                Assert.False(AcceptancePolicyShardPlanner.ChangeScopedAcceptanceEnabled());
            }

            variables["MCG_ACCEPTANCE_CHANGE_SCOPED"] = "1";
            foreach (var enabled in new[] { "1", "true", "yes", "on" })
            {
                variables["MCG_ACCEPTANCE_FULL_SHARDS"] = enabled;
                Assert.True(AcceptancePolicyShardPlanner.BuildPolicyShardPlan(
                    ["src/Mcg.AgentOrchestrator.App/Cli/ConsoleViews.cs"]).ForceFull);
            }

            foreach (var disabled in new string?[] { null, "", " ", "0", "false", "no", "off" })
            {
                variables["MCG_ACCEPTANCE_FULL_SHARDS"] = disabled;
                Assert.False(AcceptancePolicyShardPlanner.BuildPolicyShardPlan(
                    ["src/Mcg.AgentOrchestrator.App/Cli/ConsoleViews.cs"]).ForceFull);
            }
        }
        finally
        {
            variables["MCG_ACCEPTANCE_FULL_SHARDS"] = previousFullShards;
            variables["MCG_ACCEPTANCE_CHANGE_SCOPED"] = previousChangeScoped;
        }
    }
}
