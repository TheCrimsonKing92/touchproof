using Mcg.AgentOrchestrator.Infrastructure;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

// Parallel-safe: argument construction uses only local settings and launches no host.
public sealed class DotnetStructuralCoverageDiscoveryTraitExclusionTests
{
    private const string Infrastructure = AcceptancePolicyShardPlanner.InfrastructureTestsProject;

    [Theory]
    [InlineData("mtp", Infrastructure, false, true, true)]
    [InlineData("vstest", Infrastructure, false, true, true)]
    [InlineData("mtp", "tests/Sample.Tests/Sample.Tests.csproj", false, true, false)]
    [InlineData("vstest", "tests/Sample.Tests/Sample.Tests.csproj", false, true, false)]
    [InlineData("mtp", Infrastructure, true, true, false)]
    [InlineData("vstest", Infrastructure, true, true, false)]
    [InlineData("mtp", Infrastructure, false, false, false)]
    [InlineData("vstest", Infrastructure, false, false, false)]
    public void UnattendedDiscovery_AppliesPoolOnlyToBroadInfrastructure(
        string runner, string project, bool filtered, bool hasPool, bool expectExclusion)
    {
        var check = new AcceptanceManifestCheck
        {
            Name = "project tests",
            Type = "dotnet-test",
            Project = project,
            Runner = runner,
            Arguments = filtered ? ["--filter", "FullyQualifiedName~Alpha"] : []
        };
        var settings = new AcceptanceGateEngineSettings
        {
            MtpInvocations =
            [
                new AcceptanceMtpInvocation
                {
                    Project = project,
                    ExecutablePathTemplate = "bin/{projectName}{executableExtension}"
                }
            ],
            BalancedLanePool = hasPool ? new AcceptanceBalancedLanePoolSettings
            {
                TraitExclusions = ["Category!=HostIntegration", "Category!=FullVerificationOnly"]
            } : null
        };
        var environment = new DotnetBuildEnvironment("lease", "root", @"C:\repo\artifacts", "lock",
            ["--artifacts-path", @"C:\repo\artifacts"], "owner");

        var arguments = DotnetStructuralCoverageDiscovery.BuildUnattendedDiscoveryArguments(
            check, settings, environment);

        if (runner == "mtp")
        {
            var exclusions = arguments.Zip(arguments.Skip(1))
                .Where(pair => pair.First == "--filter-not-trait")
                .Select(pair => pair.Second);
            string[] expected = expectExclusion
                ? ["Category=HostIntegration", "Category=AcceptanceOptIn", "Category=FullVerificationOnly"]
                : ["Category=HostIntegration", "Category=AcceptanceOptIn"];
            Assert.Equal(expected, exclusions);
        }
        else
        {
            var filter = Array.IndexOf(arguments, "--filter");
            Assert.True(filter >= 0);
            Assert.Equal(expectExclusion
                ? "Category!=HostIntegration&Category!=AcceptanceOptIn&Category!=FullVerificationOnly"
                : "Category!=HostIntegration&Category!=AcceptanceOptIn", arguments[filter + 1]);
        }
    }
}
