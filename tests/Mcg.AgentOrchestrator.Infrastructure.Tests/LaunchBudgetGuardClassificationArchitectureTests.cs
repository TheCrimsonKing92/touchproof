using Mcg.AgentOrchestrator.App.Orchestration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: the repository scan is read-only and each control owns its temporary tree.
[LiveTreeStructural]
public sealed class LaunchBudgetGuardClassificationArchitectureTests
{
    private const string ProjectName = "Mcg.AgentOrchestrator.Infrastructure.Tests";

    private sealed record Exemption(string TestClass, string Reason);
    private sealed record CeilingClass(string TestClass, string Marker);
    private sealed record ClassPart(string QualifiedName, string TestClass, bool DeclaresTest, string? Marker);

    private static readonly Exemption[] Exemptions =
    [
        new("AcceptanceCohortWorkflowTestsLongCohortRepeatedRunsSetupBudgetTests", "Bounds construction and warm copying of the repeated-run cohort fixture."),
        new("AdditiveConflictGitFixtureLaunchTests", "Pins the additive-conflict fixture's constructor and rebase probe shapes."),
        new("AutoRebindPatchEquivalenceFixtureSetupBudgetTests", "Bounds seed and worktree setup for the patch-equivalence fixture."),
        new("BatchLoopGitRepositoryTemplateTests", "Pins the probe savings from copying the batch-loop fixture repository."),
        new("BranchAbsentInProcessConfirmationTests", "Checks that individual absent-ref lookups skip Git or use the expected fallback."),
        new("CandidateIdentityGitLaunchBudgetTests", "Pins the small launch count for a candidate identity lookup and its memo hit and miss."),
        new("ChangeRiskClassificationMemoTests", "Pins diff launches on change-risk memo hits and invalidations."),
        new("ChaosGateSeededRepositoryTemplateTests", "Pins the probe savings from copying the chaos-gate fixture seed."),
        new("CliAcceptanceGitRepositoryTemplateTests", "Pins the probe savings from copying the CLI acceptance fixture repository."),
        new("CliCommandResourceHelperCoverageTests", "Checks the Git probes made by the CLI resource helpers on their test inputs."),
        new("CohortCandidateTemplateTests", "Pins update-index refreshes when copying a warm candidate template."),
        new("CurrentBranchInProcessReadTests", "Checks current-branch lookups for zero launches on modeled layouts and targeted fallback otherwise."),
        new("DogfoodFixtureTemplateTests", "Measures the Git probe savings of the dogfood fixture template."),
        new("FailedRoundCheckpointRepositoryTemplateTests", "Pins the probe savings from copying the failed-round checkpoint fixture repository."),
        new("FastForwardEqualCommitSkipTests", "Checks that base-equal worktrees skip status and merge and that a behind-base worktree still fast-forwards."),
        new("FixtureRepositoryWriterTests", "Checks the probes made when the fixture writer constructs Git objects and refs."),
        new("GitCliTestsSeededRepositoryTemplate", "Pins seed-copy and isolated commit probe counts for the Git CLI fixture."),
        new("GitCommitLaunchCountRepositoryTemplateTests", "Compares warm copying with the four probes needed to construct its fixture seed."),
        new("GitCommitLaunchCountSeededRepositoryTemplateTests", "Pins warm seed-copy probes and the shape of isolated commit operations."),
        new("GitLaunchWindowCensusTests", "Checks census observer accounting with fixture probes and synthetic launch records."),
        new("GitMetadataLookupCallSiteTests", "Checks that specific metadata lookup callers avoid path-query probes."),
        new("GitMetadataLookupSeamParityTests", "Checks head lookup parity and probe routing at the metadata lookup seam."),
        new("GitPathQueryParityTests", "Checks the path-query fallback and the probes removed by in-process path resolution."),
        new("GitProbeRefFileFastPathFallbackTests", "Pins the fallback probes made when the ref-file reader declines an expression."),
        new("GitProbeRefFileFastPathParityTests", "Checks ref-file resolution parity and zero-probe behavior for supported expressions."),
        new("GitRefFileResolverFixtureConfigParityTests", "Checks Git probe use in ref resolution under controlled fixture configurations."),
        new("GitRefFileResolverParityTests", "Pins the zero-or-one launch shape for resolving a single ref or object expression."),
        new("GitRevisionReaderFileFastPathTests", "Checks cold revision and current-branch reads for their local fallback probe shape."),
        new("GitRevisionReaderTests", "Checks Git revision lookups against the CLI and pins fallback launches on individual reads."),
        new("GoalBranchScenarioTemplateTests", "Compares Git probe use for a goal-branch fixture template and its hand-built seed."),
        new("GoalRepositoryWorktreeProvisionerFixtureRefReadTests", "Pins the verbs used by the provisioner fixture's ref reads and delegation."),
        new("GoalRepositoryWorktreeProvisionerFixtureSeedTests", "Checks that the provisioner fixture can copy a warm seed without Git."),
        new("GoalWorktreeTestsGitCommitLaunchCount", "Pins the launch shape of individual Git commit operations in a goal worktree."),
        new("GroupedAdmissionPrepFactReuseTests", "Checks that a cached merge-conflict preparation step skips the probes used on a miss."),
        new("HeadLookupReaderRoutingTests", "Checks that repeated calls to the head lookup helpers each stay in process."),
        new("InProcessGitFunnelCensusShapeFallbackTests", "Pins census behavior for scoped Git observation and a single status launch."),
        new("InProcessGitFunnelEquivalenceTests", "Checks that modeled Git operations avoid the probe launches used by the oracle."),
        new("InProcessGitFunnelGeneralFormsLaunchScopeTests", "Checks that the funnel launches Git only within the expected observation scope."),
        new("LandingExecutorTestsGitRepositoryTemplate", "Pins the Git probe savings of copying the landing executor's fixture repository."),
        new("LongCohortCandidateSetupLaunchBudgetTests", "Bounds copying a warm candidate recipe relative to constructing its fixture seed."),
        new("MainBranchGitRepositoryTemplateTests", "Pins the probe savings of copying the default-main fixture repository."),
        new("MaterializationScriptedGitRunnerTests", "Checks that a scripted materialization runner intercepts Git probes at its seam."),
        new("MergeTrainDeferralFixtureEquivalenceTests", "Compares setup probes for the templated and hand-built merge-train deferral fixtures."),
        new("MergeTrainFocusedRecheckTests", "Checks Git probes used to set up or prepare the focused recheck fixture."),
        new("MergeTrainRecheckFixtureTemplateTests", "Measures the Git probes used to construct and copy the merge-train recheck fixture."),
        new("MultiRepositoryAcceptanceGateSeedTemplateTests", "Pins the probes remaining when reusing the acceptance gate's fixture seed."),
        new("MultiRepositoryBranchTipReaderTests", "Pins the exact fallback commands for a single branch tip read."),
        new("ProgressiveReviewSteeringRepositoryTemplateTests", "Pins the probe savings of copying the progressive-review steering fixture."),
        new("RegistryAwareMergeFixtureSetupBudgetTests", "Bounds setup of the registry-aware merge fixture and its small merge cases."),
        new("RemoteLaneSlotTimingSidecarTests", "Uses synthetic sidecar counts to check bound evaluation and result rendering."),
        new("SoloRepairFindingRecheckEligibilityTests", "Pins the probes for computing a clean or dirty repair-finding scope."),
        new("TickTestImpactPlanMemoInProcessReuseTests", "Checks that impact-plan memo validation uses supported in-process Git reads."),
        new("WorkerBuildSeedTests", "Pins setup commands for the worker-build fixture's seeded checkout."),
        new("WorkerDispatchTestsSeededRepositoryFixtureGitCommitLaunchCount", "Pins commit and setup probes on an isolated worker-dispatch fixture."),
        new("WorkerDispatchTestsWorkerResultClassification", "Pins setup probes for worker-result classification fixture repositories."),
        new("WorkerGitContextSingleStatusTests", "Pins the status and diff command shape of a worker's changed-file query."),
        new("WorkerResultClassificationFixtureSetupBudgetTests", "Bounds construction and copying of classification fixtures across test cases."),
        new("WorkTreeInProcessConfirmationTests", "Pins fallback launch counts for individual worktree-location confirmations."),
        new("WorktreeChangeSetConfigKeyParityTests", "Checks probe routing for a change-set read under specific Git configuration overrides."),
        new("WorktreeChangeSetFallbackTests", "Checks the status fallback and permitted tree-list probes for a single change-set read."),
        new("WorktreeChangeSetLaunchCountTests", "Pins cold and warm lookup probes for a single worktree digest."),
        new("WorktreeChangeSetParityTests", "Checks that modeled change-set reads agree with Git and issue only permitted tree-list probes."),
        new("WorktreeDirtyTreeEquivalenceTests", "Pins the commands used by a modeled dirty-tree digest and its oracle."),
        new("WorktreeDirtyTreeFallbackTests", "Pins the allowed commands for individual dirty-tree fallback shapes."),
        new("WorktreeDirtyTreeLaunchBudgetTests", "Pins the ls-tree and status launch shapes of individual dirty-tree checks."),
        new("WorktreeRootIgnoredInProcessTests", "Checks that a root-level ignore lookup resolves without starting Git."),
        new("WorktreeSetupTemplateEquivalenceTests", "Pins update-index refreshes and setup probes for worktree template copies."),
        new("WorktreeTreeDigestEquivalenceTests", "Checks launch shape alongside digest parity for individual fixture states."),
        new("WorktreeTreeDigestLaunchCountTests", "Pins the exact lookup verbs required for each worktree digest state."),
        new("WorktreeTreeDigestResolverFallbackTests", "Pins the commands used by a digest when in-process ref resolution declines."),
        new("WorktreeVerifyLookupReaderTests", "Checks Git probe use at individual verification-ref lookup and reuse boundaries.")
    ];

    [Fact]
    public void EveryGitLaunchCeilingClassIsRegisteredOrExempt()
    {
        var root = VerifiedRepositoryRoot.Find();
        var names = PreTesterLaunchBudgetGuardClasses.Entries.Select(entry => entry.TestClass).ToArray();
        var ceilings = FindCeilingClasses(Path.Combine(root, "tests", ProjectName));
        var detectedNames = ceilings.Select(ceiling => ceiling.TestClass).ToHashSet(StringComparer.Ordinal);

        var unclassified = Unclassified(ceilings, names, Exemptions.Select(entry => entry.TestClass));
        Assert.True(unclassified.Length == 0,
            $"Classify these Git launch ceilings: {string.Join(", ", unclassified)}");
        Assert.Empty(names.Except(detectedNames, StringComparer.Ordinal));
        Assert.Empty(Exemptions.Select(entry => entry.TestClass).Except(detectedNames, StringComparer.Ordinal));

        var resolution = DeveloperDeferredTestSelections.ResolveNames(root, names, requireUniqueSourceFile: true);
        Assert.Empty(resolution.NotRun);
        Assert.All(resolution.Selections, selection => Assert.Equal(ProjectName, selection.TestProject));
    }

    [Fact]
    public void ExemptionsHaveReasonsAndDoNotOverlapTheRegistry()
    {
        Assert.All(Exemptions, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Reason),
            $"{entry.TestClass} needs a written exemption reason."));
        Assert.DoesNotContain(Exemptions, entry => PreTesterLaunchBudgetGuardClasses.ContainsClass(entry.TestClass));
    }

    [Theory]
    [InlineData("SyntheticCeiling", "HostCapacitySlotGitCensus.GitLaunchDelta launches = default; Assert.Equal(0, launches.Launches);")]
    [InlineData("SyntheticCeiling", "var (_, counts) = FixtureGitLaunchBudget.Measure(\"fixture\", () => 0); Assert.Equal(0, counts.Total);")]
    [InlineData("SyntheticCeiling", "Assert.Equal(0, HeavyFixtureGitLaunchBoundCheck.Baselines.Sum(entry => entry.Launches));")]
    [InlineData("SyntheticCeiling", "var git = new GitLaunches(); Assert.Empty(git.Commands);")]
    [InlineData("SyntheticLaunchBudgetTests", "Assert.Empty(launches);")]
    [InlineData("SyntheticCeiling", "using var git = InfrastructureTestSupport.CountGitProbeLaunches(); Assert.Equal(0, git.Count);")]
    [InlineData("SyntheticCeiling", "using var fixture = new WorktreeTreeDigestFixture(); Assert.Empty(fixture.Launches);")]
    public void SyntheticCeilingIsReportedByClassName(string name, string assertion)
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var source = Path.Combine(root, "tests", ProjectName, "nested");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "Fixture.cs"), $$"""
                public partial class {{name}}
                {
                    [Fact] public void ChecksTheCeiling() => Probe.CheckBudget();
                }
                public class SiblingTests
                {
                    [Fact] public void ChecksText() => Assert.Equal("new GitLaunches()", "new GitLaunches()");
                }
                """);
            File.WriteAllText(Path.Combine(source, "FixtureBudget.cs"), $$"""
                public partial class {{name}}
                {
                    private static class Probe
                    {
                        public static void CheckBudget() { {{assertion}} }
                    }
                }
                """);

            var ceilings = FindCeilingClasses(Path.Combine(root, "tests", ProjectName));
            var listed = PreTesterLaunchBudgetGuardClasses.Entries.Select(entry => entry.TestClass).ToArray();
            var exempted = Exemptions.Select(entry => entry.TestClass).ToArray();
            Assert.StartsWith($"{name} (", Assert.Single(Unclassified(ceilings, listed, exempted)));
            Assert.Empty(Unclassified(ceilings, listed.Append(name), exempted));
            Assert.Empty(Unclassified(ceilings, listed, exempted.Append(name)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string[] Unclassified(IEnumerable<CeilingClass> ceilings, IEnumerable<string> listed,
        IEnumerable<string> exempted)
    {
        var classified = listed.Concat(exempted).ToHashSet(StringComparer.Ordinal);
        return ceilings.Where(ceiling => !classified.Contains(ceiling.TestClass))
            .Select(ceiling => $"{ceiling.TestClass} ({ceiling.Marker})").Order(StringComparer.Ordinal).ToArray();
    }

    private static CeilingClass[] FindCeilingClasses(string sourceRoot)
    {
        Assert.True(Directory.Exists(sourceRoot), $"Missing Git launch budget test source root '{sourceRoot}'.");
        return DeveloperDeferredTestSelections.EnumerateSourceFiles(sourceRoot)
            .SelectMany(ReadClassParts)
            .GroupBy(part => part.QualifiedName, StringComparer.Ordinal)
            .Where(parts => parts.Any(part => part.DeclaresTest))
            .Select(parts => (parts.First().TestClass, Marker: parts.FirstOrDefault(part => part.Marker is not null)?.Marker))
            .Where(match => match.Marker is not null)
            .Select(match => new CeilingClass(match.TestClass, match.Marker!))
            .ToArray();
    }

    private static IEnumerable<ClassPart> ReadClassParts(string path)
    {
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path);
        var error = tree.GetDiagnostics().FirstOrDefault(item => item.Severity == DiagnosticSeverity.Error);
        if (error is not null)
            throw new InvalidDataException($"Cannot inspect Git launch budget test source '{path}'. {error}");

        return tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Select(declaration => new ClassPart(QualifiedName(declaration), declaration.Identifier.ValueText,
                DeclaresTest(declaration), FindMarker(declaration)));
    }

    private static string QualifiedName(ClassDeclarationSyntax declaration) =>
        string.Join(".", declaration.AncestorsAndSelf().Reverse().Select(node => node switch
        {
            BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
            TypeDeclarationSyntax type => $"{type.Identifier.ValueText}`{type.Arity}",
            _ => null
        }).OfType<string>());

    private static bool DeclaresTest(ClassDeclarationSyntax declaration) =>
        declaration.Members.OfType<MethodDeclarationSyntax>().SelectMany(method => method.AttributeLists)
            .SelectMany(list => list.Attributes).Any(attribute => attribute.Name.GetLastToken().ValueText is
                "Fact" or "FactAttribute" or "Theory" or "TheoryAttribute");

    // Census deltas, shared probe counters and recorder constructors mark real launch measurements.
    // Heavy-fixture baselines mark aggregate bounds. The class suffix also covers bespoke verb budgets.
    // Worktree digest tests can assert directly on the shared fixture's captured Launches collection.
    private static string? FindMarker(ClassDeclarationSyntax declaration)
    {
        if (declaration.Identifier.ValueText.EndsWith("LaunchBudgetTests", StringComparison.Ordinal))
            return "LaunchBudgetTests class suffix";

        // Nested helpers can hold a class's budget assertions. Nested tests are scanned as their own classes.
        var nodes = declaration.DescendantNodes(node => node is not ClassDeclarationSyntax nested ||
            nested == declaration || !DeclaresTest(nested)).ToArray();
        var identifiers = nodes.OfType<IdentifierNameSyntax>().Select(node => node.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);
        if (identifiers.Contains("GitLaunchDelta")) return "GitLaunchDelta";
        if (identifiers.Contains("CountGitProbeLaunches")) return "CountGitProbeLaunches";
        if (identifiers.Contains("FixtureGitLaunchBudget") || (identifiers.Contains("Measure") && declaration.Ancestors()
            .SelectMany(node => node.ChildNodes().OfType<UsingDirectiveSyntax>())
            .Any(directive => directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) &&
                directive.Name?.GetLastToken().ValueText == "FixtureGitLaunchBudget")))
            return "FixtureGitLaunchBudget";
        if (nodes.OfType<MemberAccessExpressionSyntax>().Any(access =>
            access.Expression.GetLastToken().ValueText == "HeavyFixtureGitLaunchBoundCheck" &&
            access.Name.Identifier.ValueText == "Baselines"))
            return "HeavyFixtureGitLaunchBoundCheck.Baselines";
        if (nodes.OfType<ObjectCreationExpressionSyntax>().Any(creation =>
            creation.Type.GetLastToken().ValueText is "GitLaunches" or "PrepGitLaunches"))
            return "Git launch recorder construction";
        if (identifiers.Contains("WorktreeTreeDigestFixture") && identifiers.Contains("Launches"))
            return "WorktreeTreeDigestFixture.Launches";
        return null;
    }
}
