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

    private sealed record Exemption(Type TestClass, string Reason);
    private sealed record CeilingClass(string QualifiedName, string Marker);
    private sealed record ClassPart(string QualifiedName, bool DeclaresTest, string? Marker);

    private static readonly Exemption[] Exemptions =
    [
        new(typeof(AcceptanceCohortWorkflowTestsLongCohortRepeatedRunsSetupBudgetTests), "Bounds construction and warm copying of the repeated-run cohort fixture."),
        new(typeof(AdditiveConflictGitFixtureLaunchTests), "Pins the additive-conflict fixture's constructor and rebase probe shapes."),
        new(typeof(AutoRebindPatchEquivalenceFixtureSetupBudgetTests), "Bounds seed and worktree setup for the patch-equivalence fixture."),
        new(typeof(BatchLoopGitRepositoryTemplateTests), "Pins the probe savings from copying the batch-loop fixture repository."),
        new(typeof(BranchAbsentInProcessConfirmationTests), "Checks that individual absent-ref lookups skip Git or use the expected fallback."),
        new(typeof(CandidateIdentityGitLaunchBudgetTests), "Pins the small launch count for a candidate identity lookup and its memo hit and miss."),
        new(typeof(ChangeRiskClassificationMemoTests), "Pins diff launches on change-risk memo hits and invalidations."),
        new(typeof(ChaosGateSeededRepositoryTemplateTests), "Pins the probe savings from copying the chaos-gate fixture seed."),
        new(typeof(CliAcceptanceGitRepositoryTemplateTests), "Pins the probe savings from copying the CLI acceptance fixture repository."),
        new(typeof(CliCommandResourceHelperCoverageTests), "Checks the Git probes made by the CLI resource helpers on their test inputs."),
        new(typeof(CohortCandidateTemplateTests), "Pins update-index refreshes when copying a warm candidate template."),
        new(typeof(CurrentBranchInProcessReadTests), "Checks current-branch lookups for zero launches on modeled layouts and targeted fallback otherwise."),
        new(typeof(DogfoodFixtureTemplateTests), "Measures the Git probe savings of the dogfood fixture template."),
        new(typeof(FailedRoundCheckpointRepositoryTemplateTests), "Pins the probe savings from copying the failed-round checkpoint fixture repository."),
        new(typeof(FastForwardEqualCommitSkipTests), "Checks that base-equal worktrees skip status and merge and that a behind-base worktree still fast-forwards."),
        new(typeof(FixtureRepositoryWriterTests), "Checks the probes made when the fixture writer constructs Git objects and refs."),
        new(typeof(GitCliTestsSeededRepositoryTemplate), "Pins seed-copy and isolated commit probe counts for the Git CLI fixture."),
        new(typeof(GitCommitLaunchCountRepositoryTemplateTests), "Compares warm copying with the four probes needed to construct its fixture seed."),
        new(typeof(GitCommitLaunchCountSeededRepositoryTemplateTests), "Pins warm seed-copy probes and the shape of isolated commit operations."),
        new(typeof(GitLaunchWindowCensusTests), "Checks census observer accounting with fixture probes and synthetic launch records."),
        new(typeof(GitMetadataLookupCallSiteTests), "Checks that specific metadata lookup callers avoid path-query probes."),
        new(typeof(GitMetadataLookupSeamParityTests), "Checks head lookup parity and probe routing at the metadata lookup seam."),
        new(typeof(GitPathQueryParityTests), "Checks the path-query fallback and the probes removed by in-process path resolution."),
        new(typeof(GitProbeRefFileFastPathFallbackTests), "Pins the fallback probes made when the ref-file reader declines an expression."),
        new(typeof(GitProbeRefFileFastPathParityTests), "Checks ref-file resolution parity and zero-probe behavior for supported expressions."),
        new(typeof(GitRefFileResolverFixtureConfigParityTests), "Checks Git probe use in ref resolution under controlled fixture configurations."),
        new(typeof(GitRefFileResolverParityTests), "Pins the zero-or-one launch shape for resolving a single ref or object expression."),
        new(typeof(GitRevisionReaderFileFastPathTests), "Checks cold revision and current-branch reads for their local fallback probe shape."),
        new(typeof(GitRevisionReaderTests), "Checks Git revision lookups against the CLI and pins fallback launches on individual reads."),
        new(typeof(GoalBranchScenarioTemplateTests), "Compares Git probe use for a goal-branch fixture template and its hand-built seed."),
        new(typeof(GoalRepositoryWorktreeProvisionerFixtureRefReadTests), "Pins the verbs used by the provisioner fixture's ref reads and delegation."),
        new(typeof(GoalRepositoryWorktreeProvisionerFixtureSeedTests), "Checks that the provisioner fixture can copy a warm seed without Git."),
        new(typeof(GoalWorktreeTestsGitCommitLaunchCount), "Pins the launch shape of individual Git commit operations in a goal worktree."),
        new(typeof(GroupedAdmissionPrepFactReuseTests), "Checks that a cached merge-conflict preparation step skips the probes used on a miss."),
        new(typeof(HeadLookupReaderRoutingTests), "Checks that repeated calls to the head lookup helpers each stay in process."),
        new(typeof(InProcessGitFunnelCensusShapeFallbackTests), "Pins census behavior for scoped Git observation and a single status launch."),
        new(typeof(InProcessGitFunnelEquivalenceTests), "Checks that modeled Git operations avoid the probe launches used by the oracle."),
        new(typeof(InProcessGitFunnelGeneralFormsLaunchScopeTests), "Checks that the funnel launches Git only within the expected observation scope."),
        new(typeof(LandingExecutorTestsGitRepositoryTemplate), "Pins the Git probe savings of copying the landing executor's fixture repository."),
        new(typeof(LongCohortCandidateSetupLaunchBudgetTests), "Bounds copying a warm candidate recipe relative to constructing its fixture seed."),
        new(typeof(MainBranchGitRepositoryTemplateTests), "Pins the probe savings of copying the default-main fixture repository."),
        new(typeof(MaterializationScriptedGitRunnerTests), "Checks that a scripted materialization runner intercepts Git probes at its seam."),
        new(typeof(MergeTrainDeferralFixtureEquivalenceTests), "Compares setup probes for the templated and hand-built merge-train deferral fixtures."),
        new(typeof(MergeTrainFocusedRecheckTests), "Checks Git probes used to set up or prepare the focused recheck fixture."),
        new(typeof(MergeTrainRecheckFixtureTemplateTests), "Measures the Git probes used to construct and copy the merge-train recheck fixture."),
        new(typeof(MultiRepositoryAcceptanceGateSeedTemplateTests), "Pins the probes remaining when reusing the acceptance gate's fixture seed."),
        new(typeof(MultiRepositoryBranchTipReaderTests), "Pins the exact fallback commands for a single branch tip read."),
        new(typeof(ProgressiveReviewSteeringRepositoryTemplateTests), "Pins the probe savings of copying the progressive-review steering fixture."),
        new(typeof(RegistryAwareMergeFixtureSetupBudgetTests), "Bounds setup of the registry-aware merge fixture and its small merge cases."),
        new(typeof(RemoteLaneSlotTimingSidecarTests), "Uses synthetic sidecar counts to check bound evaluation and result rendering."),
        new(typeof(SoloRepairFindingRecheckEligibilityTests), "Pins the probes for computing a clean or dirty repair-finding scope."),
        new(typeof(TickTestImpactPlanMemoInProcessReuseTests), "Checks that impact-plan memo validation uses supported in-process Git reads."),
        new(typeof(WorkerBuildSeedTests), "Pins setup commands for the worker-build fixture's seeded checkout."),
        new(typeof(WorkerDispatchTestsSeededRepositoryFixtureGitCommitLaunchCount), "Pins commit and setup probes on an isolated worker-dispatch fixture."),
        new(typeof(WorkerDispatchTestsWorkerResultClassification), "Pins setup probes for worker-result classification fixture repositories."),
        new(typeof(WorkerGitContextSingleStatusTests), "Pins the status and diff command shape of a worker's changed-file query."),
        new(typeof(WorkerResultClassificationFixtureSetupBudgetTests), "Bounds construction and copying of classification fixtures across test cases."),
        new(typeof(WorkTreeInProcessConfirmationTests), "Pins fallback launch counts for individual worktree-location confirmations."),
        new(typeof(WorktreeChangeSetConfigKeyParityTests), "Checks probe routing for a change-set read under specific Git configuration overrides."),
        new(typeof(WorktreeChangeSetFallbackTests), "Checks the status fallback and permitted tree-list probes for a single change-set read."),
        new(typeof(WorktreeChangeSetLaunchCountTests), "Pins cold and warm lookup probes for a single worktree digest."),
        new(typeof(WorktreeChangeSetParityTests), "Checks that modeled change-set reads agree with Git and issue only permitted tree-list probes."),
        new(typeof(WorktreeDirtyTreeEquivalenceTests), "Pins the commands used by a modeled dirty-tree digest and its oracle."),
        new(typeof(WorktreeDirtyTreeFallbackTests), "Pins the allowed commands for individual dirty-tree fallback shapes."),
        new(typeof(WorktreeDirtyTreeLaunchBudgetTests), "Pins the ls-tree and status launch shapes of individual dirty-tree checks."),
        new(typeof(WorktreeRootIgnoredInProcessTests), "Checks that a root-level ignore lookup resolves without starting Git."),
        new(typeof(WorktreeSetupTemplateEquivalenceTests), "Pins update-index refreshes and setup probes for worktree template copies."),
        new(typeof(WorktreeTreeDigestEquivalenceTests), "Checks launch shape alongside digest parity for individual fixture states."),
        new(typeof(WorktreeTreeDigestLaunchCountTests), "Pins the exact lookup verbs required for each worktree digest state."),
        new(typeof(WorktreeTreeDigestResolverFallbackTests), "Pins the commands used by a digest when in-process ref resolution declines."),
        new(typeof(WorktreeVerifyLookupReaderTests), "Checks Git probe use at individual verification-ref lookup and reuse boundaries.")
    ];

    [Fact]
    public void EveryGitLaunchCeilingClassIsRegisteredOrExempt()
    {
        var root = VerifiedRepositoryRoot.Find();
        var ceilings = FindCeilingClasses(Path.Combine(root, "tests", ProjectName));
        var detectedNames = ceilings.Select(ceiling => ceiling.QualifiedName).ToHashSet(StringComparer.Ordinal);
        var registered = RegisteredClassNames();
        var exempted = ExemptedClassNames();

        var unclassified = Unclassified(ceilings, registered, exempted);
        Assert.True(unclassified.Length == 0,
            $"Classify these Git launch ceilings: {string.Join(", ", unclassified)}");
        Assert.Empty(registered.Except(detectedNames, StringComparer.Ordinal));
        Assert.Empty(exempted.Except(detectedNames, StringComparer.Ordinal));

        var names = PreTesterLaunchBudgetGuardClasses.Entries.Select(entry => entry.TestClass).ToArray();
        var resolution = DeveloperDeferredTestSelections.ResolveNames(root, names, requireUniqueSourceFile: true);
        Assert.Empty(resolution.NotRun);
        Assert.All(resolution.Selections, selection => Assert.Equal(ProjectName, selection.TestProject));
    }

    [Fact]
    public void ExemptionsHaveReasonsAndDoNotOverlapTheRegistry()
    {
        Assert.All(Exemptions, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Reason),
            $"{entry.TestClass} needs a written exemption reason."));
        Assert.Empty(ExemptedClassNames().Intersect(RegisteredClassNames(), StringComparer.Ordinal));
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
            var listed = RegisteredClassNames();
            var exempted = ExemptedClassNames();
            Assert.StartsWith($"{name} (", Assert.Single(Unclassified(ceilings, listed, exempted)));
            Assert.Empty(Unclassified(ceilings, listed.Append(name), exempted));
            Assert.Empty(Unclassified(ceilings, listed, exempted.Append(name)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExemptionDoesNotCoverSameNamedClassInAnotherNamespace()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "Fixture.cs"), """
                public class CandidateIdentityGitLaunchBudgetTests
                {
                    [Fact] public void ChecksTheCeiling() => Assert.Empty(launches);
                }
                namespace OtherNamespace
                {
                    public class CandidateIdentityGitLaunchBudgetTests
                    {
                        [Fact] public void ChecksTheCeiling() => Assert.Empty(launches);
                    }
                }
                """);

            var ceilings = FindCeilingClasses(root);
            Assert.Equal(2, ceilings.Length);
            Assert.StartsWith("OtherNamespace.CandidateIdentityGitLaunchBudgetTests (",
                Assert.Single(Unclassified(ceilings, RegisteredClassNames(), ExemptedClassNames())));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Resolve each simple selector to the same qualified identity used by the source scan.
    private static IEnumerable<string> RegisteredClassNames()
    {
        var typesByName = typeof(LaunchBudgetGuardClassificationArchitectureTests).Assembly.GetTypes()
            .ToLookup(type => type.Name, StringComparer.Ordinal);
        return PreTesterLaunchBudgetGuardClasses.Entries
            .Select(entry => Assert.Single(typesByName[entry.TestClass]).FullName!).ToArray();
    }

    private static IEnumerable<string> ExemptedClassNames() => Exemptions.Select(entry => entry.TestClass.FullName!);

    private static string[] Unclassified(IEnumerable<CeilingClass> ceilings, IEnumerable<string> listed,
        IEnumerable<string> exempted)
    {
        var classified = listed.Concat(exempted).ToHashSet(StringComparer.Ordinal);
        return ceilings.Where(ceiling => !classified.Contains(ceiling.QualifiedName))
            .Select(ceiling => $"{ceiling.QualifiedName} ({ceiling.Marker})").Order(StringComparer.Ordinal).ToArray();
    }

    private static CeilingClass[] FindCeilingClasses(string sourceRoot)
    {
        Assert.True(Directory.Exists(sourceRoot), $"Missing Git launch budget test source root '{sourceRoot}'.");
        return DeveloperDeferredTestSelections.EnumerateSourceFiles(sourceRoot)
            .SelectMany(ReadClassParts)
            .GroupBy(part => part.QualifiedName, StringComparer.Ordinal)
            .Where(parts => parts.Any(part => part.DeclaresTest))
            .Select(parts => (parts.Key, Marker: parts.FirstOrDefault(part => part.Marker is not null)?.Marker))
            .Where(match => match.Marker is not null)
            .Select(match => new CeilingClass(match.Key, match.Marker!))
            .ToArray();
    }

    private static IEnumerable<ClassPart> ReadClassParts(string path)
    {
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path);
        var error = tree.GetDiagnostics().FirstOrDefault(item => item.Severity == DiagnosticSeverity.Error);
        if (error is not null)
            throw new InvalidDataException($"Cannot inspect Git launch budget test source '{path}'. {error}");

        return tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Select(declaration => new ClassPart(QualifiedName(declaration),
                DeclaresTest(declaration), FindMarker(declaration)));
    }

    // Match Type.FullName for namespace, nested type and generic arity boundaries.
    private static string QualifiedName(ClassDeclarationSyntax declaration)
    {
        var scope = declaration.Ancestors().Reverse();
        var namespaces = scope.OfType<BaseNamespaceDeclarationSyntax>()
            .Select(ns => string.Concat(ns.Name.DescendantTokens().Select(token => token.ValueText)));
        var types = scope.OfType<TypeDeclarationSyntax>().Append(declaration)
            .Select(type => type.Arity == 0 ? type.Identifier.ValueText : $"{type.Identifier.ValueText}`{type.Arity}");
        return string.Join(".", namespaces.Append(string.Join("+", types)));
    }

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
