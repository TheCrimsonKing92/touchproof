// Parallel-safe: reads repository metadata and captures discovery commands in isolated temporary worktrees.
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using static Mcg.AgentOrchestrator.Infrastructure.DotnetStructuralCoverageDiscovery;

[LiveTreeStructural]
public sealed class FullVerificationOnlyPlacementTests
{
    private const string Trait = "Category=FullVerificationOnly";

    [Fact]
    public void BalancedLanesExcludeTaggedMethodsAndMainShardsKeepThem()
    {
        System.Reflection.MethodInfo[] targets =
        [
            typeof(BoardFillSnapshotMeasurementTests).GetMethod(
                nameof(BoardFillSnapshotMeasurementTests.Three_arms_report_cost_through_the_first_matching_scheduling_decision))!,
            typeof(AcceptanceCohortWorkflowTestsLongCohortRepeatedRuns).GetMethod(
                nameof(AcceptanceCohortWorkflowTestsLongCohortRepeatedRuns.ProductionBatch_LongCohortGateLandsBothGoalsAcrossRepeatedRuns))!,
            typeof(PreTesterResolverCorpusTests).GetMethod(
                nameof(PreTesterResolverCorpusTests.ReplaysSealedCorpusWithIndependentlyStagedFullApps))!,
            typeof(MultiRepositoryLandingRepairLaunchBudgetTests).GetMethod(
                nameof(MultiRepositoryLandingRepairLaunchBudgetTests.LandingRepairCases_WarmSeed_ReportsRealGitLaunches))!,
            typeof(RepositoryLayoutConventionsSnapshotTests).GetMethod(
                nameof(RepositoryLayoutConventionsSnapshotTests.RealRepositoryOverloadsReturnIdenticalOrderedViolations))!,
            typeof(BoardFillSnapshotMeasurementTests).GetMethod(
                nameof(BoardFillSnapshotMeasurementTests.Bounded_windows_report_paired_costs_and_freshness))!,
        ];
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var lanes = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, root).Lanes;
        var source = File.ReadAllText(Path.Combine(root, "src", "Mcg.AgentOrchestrator.App",
            "Orchestration", "MainVerificationRemoteShardRunner.cs"));
        Assert.Contains("var filter = $\"({selection})&Category!=HostIntegration\";", source, StringComparison.Ordinal);
        Assert.DoesNotContain("FullVerificationOnly", source, StringComparison.Ordinal);
        Assert.DoesNotContain("TraitExclusions", source, StringComparison.Ordinal);

        foreach (var method in targets)
        {
            var test = Describe(method);
            Assert.Contains(method.GetCustomAttributes(typeof(TraitAttribute), false).Cast<TraitAttribute>(),
                trait => trait.Name == "Category" && trait.Value == "FullVerificationOnly");
            var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, test.TypeName));
            var routine = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(lane.Filter).ToArray();
            Assert.True(AcceptanceCheckCommandBuilder.HasMtpTraitExclusion(routine, Trait));
            Assert.Empty(MtpFilterArgumentSemantics.Select(routine, [test]));
            var shard = $"(FullyQualifiedName={test.TypeName})&Category!=HostIntegration";
            Assert.Single(MtpFilterArgumentSemantics.Select(
                AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(shard).ToArray(), [test]));
        }
    }

    [Fact]
    public void BalancedLaneKeepsFixtureParity()
    {
        var fixture = Describe(typeof(RepositoryLayoutConventionsSnapshotTests).GetMethod(
            nameof(RepositoryLayoutConventionsSnapshotTests.FixtureOverloadsReturnIdenticalOrderedViolations))!);
        Assert.DoesNotContain(new KeyValuePair<string, string>("Category", "FullVerificationOnly"), fixture.Traits);
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var lanes = AcceptanceInfrastructureLaneResolver.ResolveIdentity(AcceptanceGateEngineSettings.Load(root), root).Lanes;
        var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, fixture.TypeName));
        Assert.StartsWith("Balanced ", lane.Name, StringComparison.Ordinal);
        var arguments = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(lane.Filter).ToArray();
        Assert.Single(MtpFilterArgumentSemantics.Select(arguments, [fixture]));
    }

    [Fact]
    public void OnlyRoutineDiscoveryAndGradingApplyPoolExclusions()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var check = Assert.Single(settings.DeclaredDotnetTestChecks, AcceptancePolicyShardPlanner.IsBroadInfrastructureTestCheck);
        var environment = new DotnetBuildEnvironment("lease", root, root, "lock", [], "owner");
        var routine = BuildUnattendedDiscoveryArguments(check, settings, environment);
        Assert.Single(routine, arg => arg == Trait);
        Assert.Single(routine, arg => arg == "Category=HostIntegration");
        Assert.DoesNotContain(Trait, BuildDiscoveryArguments(check, settings, environment));

        var vstest = new Check { Type = check.Type, Project = check.Project, Runner = "vstest" };
        var arguments = BuildUnattendedDiscoveryArguments(vstest, settings, environment);
        var clauses = arguments[Array.IndexOf(arguments, "--filter") + 1].Split('&');
        Assert.Single(clauses, clause => clause == "Category!=FullVerificationOnly");
        Assert.Single(clauses, clause => clause == "Category!=HostIntegration");

        var shard = new Check
        {
            Type = check.Type, Project = check.Project, Runner = check.Runner,
            Arguments = ["--filter-class", nameof(RepositoryLayoutConventionsSnapshotTests),
                "--filter-not-trait", "Category=HostIntegration"]
        };
        var exclusion = ("Category", "FullVerificationOnly");
        Assert.Contains(exclusion, GateTestObligationTraitExclusionFollow.ReadCheckExclusions(check, settings)!);
        Assert.DoesNotContain(exclusion, GateTestObligationTraitExclusionFollow.ReadCheckExclusions(shard, settings)!);
    }

    [Fact]
    public void DiscoveryAndBalancedPoolExcludeTheSameClassAndMethodCategories()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var check = Assert.Single(settings.DeclaredDotnetTestChecks, AcceptancePolicyShardPlanner.IsBroadInfrastructureTestCheck);
        var environment = new DotnetBuildEnvironment("lease", root, root, "lock", [], "owner");
        var discovery = BuildUnattendedDiscoveryArguments(check, settings, environment);
        var lanes = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, root).Lanes;
        var tagged = Describe(typeof(RepositoryLayoutConventionsSnapshotTests).GetMethod(
            nameof(RepositoryLayoutConventionsSnapshotTests.RealRepositoryOverloadsReturnIdenticalOrderedViolations))!);
        var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, tagged.TypeName));
        var pool = AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(lane.Filter).ToArray();

        // AcceptanceOptIn is an independent unattended discovery rule.
        var discoveryFilters = TraitFilters(discovery, "Category=AcceptanceOptIn");
        var poolFilters = TraitFilters(pool);
        Assert.Equal(poolFilters, discoveryFilters);
        var host = Describe(typeof(HostFixture).GetMethod(nameof(HostFixture.Example))!);
        var control = Describe(typeof(RepositoryLayoutConventionsSnapshotTests).GetMethod(
            nameof(RepositoryLayoutConventionsSnapshotTests.FixtureOverloadsReturnIdenticalOrderedViolations))!);
        MtpTestRunnerScriptTests.ManagedTestDescriptor[] catalog = [host, tagged, control];
        Assert.Equal(control, Assert.Single(MtpFilterArgumentSemantics.Select(discoveryFilters, catalog)));
        Assert.Equal(control, Assert.Single(MtpFilterArgumentSemantics.Select(poolFilters, catalog)));

        static string[] TraitFilters(string[] arguments, string? independentExclusion = null) => arguments
            .Select((value, index) => (value, index))
            .Where(pair => pair.value == "--filter-not-trait")
            .Select(pair => arguments[pair.index + 1])
            .Where(value => value != independentExclusion)
            .Order(StringComparer.Ordinal)
            .SelectMany(value => new[] { "--filter-not-trait", value })
            .ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuralCoverageUsesInjectedLaneExclusionsForBothWorktrees(bool useProjectHome)
    {
        var root = Directory.CreateTempSubdirectory("placement-").FullName;
        try
        {
            var candidate = CreateWorktree("candidate", "FullVerificationOnly");
            var main = CreateWorktree("main", "BaselineOnly");
            string? projectHome = null;
            if (useProjectHome)
            {
                projectHome = Path.Combine(root, "home");
                WriteManifest(projectHome, "HomeOnly");
            }
            var settings = AcceptanceGateEngineSettings.Load(candidate, projectHome);
            WriteManifest(projectHome ?? Path.Combine(candidate, "config"), "DiskOnly");
            var overrides = new GoalAcceptanceVerifierTestOverrides
            {
                ResolveMainWorktreePathForTests = _ => main,
                ResolveDeletedTestFilesForTests = _ => [],
                MainBaselineDiscoveryCacheEnabled = false
            };
            var filters = new Dictionary<string, string>();
            var source = new GoalAcceptanceVerifier(overrides, (args, path, _) =>
            {
                if (args.Contains("--list-tests"))
                    filters.Add(path, args[Array.IndexOf(args, "--filter") + 1]);
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "DISCOVERED_TEST: Fixture.Parity"));
            });
            await using var owner = AcceptanceExecutionOwners.CreateAttemptForVerifierCompatibility(
                candidate, null, null, default, settings,
                new(_ => "candidate-tree", _ => "main-commit", _ => "candidate-commit"), projectHome);
            var verifier = new GoalAcceptanceVerifier(source, (IAcceptanceRunExecutionContext)owner);
            Assert.Same(settings, verifier.EngineSettings);
            await verifier.RunStructuralCoverageForTests(candidate, null, ["src/Sample.cs"], false, []);

            foreach (var path in new[] { candidate, main })
            {
                var clauses = filters[path].Split('&');
                Assert.Contains(useProjectHome ? "Category!=HomeOnly" : "Category!=FullVerificationOnly", clauses);
                Assert.DoesNotContain("Category!=BaselineOnly", clauses);
                Assert.DoesNotContain("Category!=DiskOnly", clauses);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        string CreateWorktree(string name, string category)
        {
            var path = Path.Combine(root, name);
            var project = AcceptancePolicyShardPlanner.InfrastructureTestsProject;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(path, project))!);
            File.WriteAllText(Path.Combine(path, project), "<Project />");
            WriteManifest(Path.Combine(path, "config"), category);
            return path;
        }

        static void WriteManifest(string directory, string category)
        {
            var project = AcceptancePolicyShardPlanner.InfrastructureTestsProject;
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "acceptance-manifest.json"), $$"""
                {
                  "version": 1,
                  "engine": {
                    "enforceStructuralCoverage": true,
                    "balancedLanePool": { "traitExclusions": ["Category!={{category}}"] }
                  },
                  "checks": [
                    { "name": "infrastructure tests", "type": "dotnet-test", "project": "{{project}}" }
                  ],
                  "forbiddenChangedPathGlobs": []
                }
                """);
        }
    }

    [Xunit.Trait("Category", "HostIntegration")]
    private sealed class HostFixture
    {
        public void Example() { }
    }

    private static MtpTestRunnerScriptTests.ManagedTestDescriptor Describe(System.Reflection.MethodInfo method)
    {
        var traits = method.DeclaringType!.CustomAttributes.Concat(method.CustomAttributes)
            .Where(attribute => attribute.AttributeType == typeof(TraitAttribute))
            .Select(attribute => new KeyValuePair<string, string>(
                (string)attribute.ConstructorArguments[0].Value!, (string)attribute.ConstructorArguments[1].Value!))
            .ToArray();
        return new(method.Name, method.Name, method.DeclaringType!.FullName!, method.Name, traits);
    }
}
