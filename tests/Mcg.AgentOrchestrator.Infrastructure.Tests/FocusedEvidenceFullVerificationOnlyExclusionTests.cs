using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

// Parallel-safe: reads the manifest and builds arguments in memory without launching a test host.
[LiveTreeStructural]
public sealed class FocusedEvidenceFullVerificationOnlyExclusionTests
{
    private const string Owner = nameof(MultiRepositoryLandingRepairLaunchBudgetTests);
    private const string Method = nameof(MultiRepositoryLandingRepairLaunchBudgetTests.LandingRepairCases_WarmSeed_ReportsRealGitLaunches);
    private readonly AcceptanceGateEngineSettings settings = AcceptanceGateEngineSettings.Load(VerifiedRepositoryRoot.Find());

    [Fact]
    public void FocusedMethodExcludesBothCategoriesOnFlagsAndQuery()
    {
        var flags = Launch(settings, Selection(Owner, Method));
        Assert.Contains("--filter-method", flags);
        Assert.DoesNotContain("--filter-query", flags);
        Assert.True(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(flags, "Category=HostIntegration"));
        Assert.True(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(flags, "Category=FullVerificationOnly"));

        var query = Query(Launch(settings, Selection("Demo.CheckTests", "Check")));
        Assert.Contains("Category!=HostIntegration", query);
        Assert.Contains("Category!=FullVerificationOnly", query);
    }

    [Fact]
    public void MainConfirmationKeepsTaggedMethodSelectable()
    {
        var flags = Launch(settings, Selection(Owner, Method), excludeFullVerificationOnly: false);
        Assert.Contains("--filter-method", flags);
        Assert.Contains($"*{Method}*", flags);
        Assert.True(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(flags, "Category=HostIntegration"));
        Assert.DoesNotContain(flags, argument => argument.Contains("FullVerificationOnly", StringComparison.Ordinal));
    }

    [Fact]
    public void FocusedClassExcludesTaggedMethods()
    {
        var flags = Launch(settings, Selection(Owner));
        Assert.Contains("--filter-class", flags);
        Assert.True(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(flags, "Category=HostIntegration"));
        Assert.True(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(flags, "Category=FullVerificationOnly"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FocusedFiltersFollowPoolExclusions(bool includeCustomCategory)
    {
        var custom = new AcceptanceGateEngineSettings
        {
            MtpInvocations = settings.MtpInvocations,
            BalancedLanePool = new()
            {
                TraitExclusions = includeCustomCategory
                    ? ["Category!=HostIntegration", "Category!=Custom"]
                    : ["Category!=HostIntegration"]
            }
        };
        var flags = Launch(custom, Selection(Owner, Method));
        var query = Query(Launch(custom, Selection("Demo.CheckTests", "Check")));
        Assert.True(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(flags, "Category=HostIntegration"));
        Assert.Contains("Category!=HostIntegration", query);
        Assert.DoesNotContain("Category=FullVerificationOnly", flags);
        Assert.DoesNotContain("Category!=FullVerificationOnly", query);
        Assert.Equal(includeCustomCategory, AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(flags, "Category=Custom"));
        Assert.Equal(includeCustomCategory, query.Contains("Category!=Custom", StringComparison.Ordinal));
    }

    [Fact]
    public void UnfocusedInfrastructureCheckKeepsTaggedMethods()
    {
        var check = Assert.Single(settings.DeclaredDotnetTestChecks, AcceptancePolicyShardPlanner.IsBroadInfrastructureTestCheck);
        Assert.Empty(check.FocusedEvidenceTokens);
        var args = Launch(settings, check);
        Assert.True(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(args, "Category=HostIntegration"));
        Assert.DoesNotContain(args, argument => argument.Contains("FullVerificationOnly", StringComparison.Ordinal));
    }

    private static string Query(string[] args)
    {
        Assert.DoesNotContain("--filter-not-trait", args);
        Assert.Contains("--filter-query", args);
        return args[Array.IndexOf(args, "--filter-query") + 1];
    }

    private static AcceptanceManifestCheck Selection(string owner, string? method = null)
    {
        var value = method is null ? owner : $"{owner}.{method}";
        var filter = "FullyQualifiedName~" + value;
        return new AcceptanceManifestCheck
        {
            Type = "dotnet-test",
            Runner = "mtp",
            Project = AcceptancePolicyShardPlanner.InfrastructureTestsProject,
            Arguments = ["--filter", filter],
            FocusedEvidenceTokens = [method is null
                ? new(filter, filter, FocusedEvidenceTokenKind.Class, owner, owner)
                : new(filter, filter, FocusedEvidenceTokenKind.Method, value, owner, ResolvedMethodOwner: owner)]
        };
    }

    private static string[] Launch(AcceptanceGateEngineSettings settings, AcceptanceManifestCheck check,
        bool excludeFullVerificationOnly = true)
    {
        var root = Path.GetTempPath();
        var environment = new DotnetBuildEnvironment("", root, root, "", [], "");
        var telemetry = new DotnetTestTelemetry([Path.Combine(root, "probe.trx")], []);
        return AcceptanceCheckCommandBuilder.BuildMtpTestArguments(check, settings, environment,
            telemetry, excludeHostIntegration: true, (_, expression) => AcceptanceCheckCommandBuilder.TranslateMtpFilter(expression),
            excludeFullVerificationOnly);
    }
}
