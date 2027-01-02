using Mcg.AgentOrchestrator.App.Orchestration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: the repository scan is read-only and each control owns its temporary tree.
[LiveTreeStructural]
public sealed class LaunchBudgetGuardClassificationArchitectureTests
{
    private const string ProjectName = "Mcg.AgentOrchestrator.Infrastructure.Tests";

    private sealed record Exemption(Type TestClass, string Reason);
    private sealed record CeilingClass(string QualifiedName, string Marker);

    private static readonly Exemption[] Exemptions =
    [
        new(typeof(AcceptanceCohortWorkflowTestsLongCohortRepeatedRunsSetupBudgetTests), "Bounds construction and warm copying of the repeated-run cohort fixture."),
        new(typeof(ActivationFailedMainRevertTests), "Bounds Git launches while constructing a repository from a warm activation-revert history template."),
        new(typeof(AdditiveConflictGitFixtureLaunchTests), "Pins the additive-conflict fixture's constructor and rebase probe shapes."),
        new(typeof(AutoRebindPatchEquivalenceFixtureSetupBudgetTests), "Bounds seed and worktree setup for the patch-equivalence fixture."),
        new(typeof(BatchLoopGitRepositoryTemplateTests), "Pins the probe savings from copying the batch-loop fixture repository."),
        new(typeof(BranchAbsentInProcessConfirmationTests), "Checks that individual absent-ref lookups skip Git or use the expected fallback."),
        new(typeof(CandidateIdentityGitLaunchBudgetTests), "Pins the small launch count for a candidate identity lookup and its memo hit and miss."),
        new(typeof(ChangeRiskClassificationMemoTests), "Pins diff launches on change-risk memo hits and invalidations."),
        new(typeof(ChaosGateSeededRepositoryTemplateTests), "Pins the probe savings from copying the chaos-gate fixture seed."),
        new(typeof(CliAcceptanceGitRepositoryTemplateTests), "Pins the probe savings from copying the CLI acceptance fixture repository."),
        new(typeof(CliCommandResourceHelperCoverageTests), "Checks the Git probes made by the CLI resource helpers on their test inputs."),
        new(typeof(CliCommandTestsTerminalSweepCommands), "HeavyFixtureBaselineGuardClasses selects this class for qualifying changes."),
        new(typeof(CliProcessEnvironmentWorkerBuildSeedTests), "Pins the seed-construction verbs for a checkout using the Git time-zone fallback."),
        new(typeof(CohortCandidateTemplateTests), "Pins update-index refreshes when copying a warm candidate template."),
        new(typeof(CommitPairLinearRangeParityTests), "Checks zero Git launches for merge-base and merge-count reads over short linear ranges and verifies fallback otherwise."),
        new(typeof(ConductorConflictIntegrationInProcessRefTests), "Pins rev-parse launches for individual conflict-integration ref lookups and fallbacks."),
        new(typeof(CurrentBranchInProcessReadTests), "Checks current-branch lookups for zero launches on modeled layouts and targeted fallback otherwise."),
        new(typeof(SoloCheckoutContextObjectReaderTests), "Checks zero Git launches for solo checkout context reads and the two-read fallback on decline."),
        new(typeof(SoloRepairInProcessRevisionReaderTests), "Checks zero Git launches for individual solo repair revision-pair reads when refs resolve or the lookup declines."),
        new(typeof(DispatchWorktreeCommitterInProcessHeadTests), "Pins rev-parse launches for an individual worktree HEAD lookup and its fallback."),
        new(typeof(DispatchWorktreeRevisionParityTests), "Checks dispatch worktree HEAD parity and pins Git launches for in-process reads and fallback."),
        new(typeof(DogfoodFixtureTemplateTests), "Measures the Git probe savings of the dogfood fixture template."),
        new(typeof(FailedRoundCheckpointRepositoryTemplateTests), "Pins the probe savings from copying the failed-round checkpoint fixture repository."),
        new(typeof(FastForwardEqualCommitSkipTests), "Checks that base-equal worktrees skip status and merge and that a behind-base worktree still fast-forwards."),
        new(typeof(FixtureRepositoryWriterTests), "Checks the probes made when the fixture writer constructs Git objects and refs."),
        new(typeof(GateWorktreeTrackedPathsTests), "Checks whether a gate snapshot launches git ls-files --cached on fallback without setting a total launch ceiling."),
        new(typeof(GitCleanEolConversionParityTests), "Pins zero status launches and at most one ls-tree launch for modeled EOL conversion fixtures."),
        new(typeof(GitCliTestsSeededRepositoryTemplate), "Pins seed-copy and isolated commit probe counts for the Git CLI fixture."),
        new(typeof(GitCommitLaunchCountRepositoryTemplateTests), "Compares warm copying with the four probes needed to construct its fixture seed."),
        new(typeof(GitCommitLaunchCountSeededRepositoryTemplateTests), "Pins warm seed-copy probes and the shape of isolated commit operations."),
        new(typeof(GitLaunchWindowCensusTests), "Checks census observer accounting with fixture probes and synthetic launch records."),
        new(typeof(GitMetadataCommonDirectoryProtectionTests), "Pins the rev-parse fallback and zero-launch cases for common-directory protection checks."),
        new(typeof(GitMetadataLookupCallSiteTests), "Checks that specific metadata lookup callers avoid path-query probes."),
        new(typeof(GitMetadataLookupQuietVerifyParityTests), "Checks that quiet rev-parse verification is answered in process with git-identical output and that a resolving ReadReference starts no git process."),
        new(typeof(GitMetadataLookupSeamFallbackTests), "Pins the exact fallback probe for individual metadata lookups that decline in-process resolution."),
        new(typeof(GitMetadataLookupSeamParityTests), "Checks head lookup parity and probe routing at the metadata lookup seam."),
        new(typeof(GitMetadataLookupTrustCtimeParityTests), "Checks zero Git launches for metadata reads with boolean core.trustctime and one launch per unproven read."),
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
        new(typeof(HostCapacitySlotGitCallerStaticDelegateTests), "Checks sidecar attribution for one or two version probes through fixture delegates."),
        new(typeof(HostCapacitySlotGitCallerTests), "Checks sidecar totals and caller attribution for controlled Git launch inputs."),
        new(typeof(HostCapacitySlotGitCensusCallerChainTests), "Checks that synthetic launches retain their counts when caller chains are folded into the sidecar."),
        new(typeof(HostCapacitySlotGitCensusTests), "Checks that supplied census records are preserved in timing rows."),
        new(typeof(HostCapacitySlotOnFirstGitTests), "Checks that an explicitly launched pair of Git probes is counted within one slot."),
        new(typeof(HostCapacityUnslottedGitLaunchTests), "Checks that individual probes produce the expected slotted or unslotted sidecar rows."),
        new(typeof(InProcessGitFunnelCensusShapeFallbackTests), "Pins census behavior for scoped Git observation and a single status launch."),
        new(typeof(InProcessGitFunnelEquivalenceTests), "Checks that modeled Git operations avoid the probe launches used by the oracle."),
        new(typeof(InProcessGitFunnelGeneralFormsLaunchScopeTests), "Checks that the funnel launches Git only within the expected observation scope."),
        new(typeof(InProcessGitFunnelMergeRevertFormsParityTests), "Checks that merge and revert launch Git in measurement scopes and on fallback, and stay in process for eligible calls outside those scopes."),
        new(typeof(InProcessGitFunnelRepositoryStateCauseParityTests), "Checks that copying a warm repository-state seed launches zero Git processes and the real-Git comparison launches one."),
        new(typeof(InProcessGitFunnelShowFormsParityTests), "Checks zero Git launches when the funnel serves show or show-ref and one launch per fallback."),
        new(typeof(InProcessGitFunnelWorktreeFormsParityTests), "Pins served worktree shapes at zero launches through the funnel and one launch with real Git."),
        new(typeof(LandingExecutorGitRunnerScopeTests), "Pins the single update-ref launch attributed to the default landing runner."),
        new(typeof(LandingExecutorTestsGitRepositoryTemplate), "Pins the Git probe savings of copying the landing executor's fixture repository."),
        new(typeof(LongCohortCandidateSetupLaunchBudgetTests), "Bounds copying a warm candidate recipe relative to constructing its fixture seed."),
        new(typeof(MainBranchGitRepositoryTemplateTests), "Pins the probe savings of copying the default-main fixture repository."),
        new(typeof(MaterializationScriptedGitRunnerTests), "Checks that a scripted materialization runner intercepts Git probes at its seam."),
        new(typeof(MergeTrainDeferralFixtureEquivalenceTests), "Compares setup probes for the templated and hand-built merge-train deferral fixtures."),
        new(typeof(MergeTrainRecheckFixtureTemplateTests), "Measures the Git probes used to construct and copy the merge-train recheck fixture."),
        new(typeof(MergeTrainTreeComposerReplayTests), "Checks that a train composition launches no worktree command and creates no workspace directory."),
        new(typeof(MergeTrainWorkspaceRemovalLaunchTests), "Pins worktree removal commands for a single cleanup, including the missing-backlink repair."),
        new(typeof(MultiRepositoryAcceptanceGateSeedTemplateTests), "Pins the probes remaining when reusing the acceptance gate's fixture seed."),
        new(typeof(MultiRepositoryAdoptedBuildPublisherTests), "Checks that constructing the adopted-build push fixture from a warm seed launches no Git processes."),
        new(typeof(MultiRepositoryBranchTipReaderTests), "Pins the exact fallback commands for a single branch tip read."),
        new(typeof(MultiRepositoryLandingRepairTests), "Checks that the setup add and commit before the repair run launch no Git processes."),
        new(typeof(MultiRepositoryPlainRefReadRatchetTests), "Checks zero Git launches for in-process plain-ref reads on the acceptance-gate fixture against real rev-parse."),
        new(typeof(OwnerGoalCommittedRangeReaderTests), "Pins zero git launches for owner console committed ranges, merge bases, candidate refs and cold workspace summaries."),
        new(typeof(PreReviewCandidateShaAccessorTests), "Compares candidate HEAD launch counts and verbs with the full evidence path."),
        new(typeof(ProgressiveReviewSteeringRepositoryTemplateTests), "Pins the probe savings of copying the progressive-review steering fixture."),
        new(typeof(ProspectiveEvidenceGateResolverClassLineageTests), "Pins cat-file, grep and merge-base launches for one extraction rewrite and read, plus the lineage fixture setup ceiling."),
        new(typeof(RegisteredWorktreeSnapshotTests), "Measures worktree add launches and warm fixture setup probes for private registered copies."),
        new(typeof(RegistryAwareMergeFixtureSetupBudgetTests), "Bounds setup of the registry-aware merge fixture and its small merge cases."),
        new(typeof(RemoteLaneSlotTimingSidecarTests), "Uses synthetic sidecar counts to check bound evaluation and result rendering."),
        new(typeof(SoloRepairFindingRecheckEligibilityTests), "Pins the probes for computing a clean or dirty repair-finding scope."),
        new(typeof(SoloRepairRecheckScopeReaderTests), "Checks Git status launches for an individual tick scope read and its background cleanliness check."),
        new(typeof(SoloRepairWorkflowTests), "Pins zero rev-parse launches for in-process ref reads and zero add or commit launches for one candidate commit."),
        new(typeof(TerminalGoalSweepReceiptDigestTests), "Checks that a scan deadline suppresses Git fallback during a sweep, with a positive control for the observer."),
        new(typeof(TickTestImpactPlanMemoInProcessReuseTests), "Checks that impact-plan memo validation uses supported in-process Git reads."),
        new(typeof(WorkerBuildRepositoryFactsInProcessIdentityTests), "Pins rev-parse launches for individual repository identity lookups and their combined fallback."),
        new(typeof(WorkerBuildSeedTests), "Pins setup commands for the worker-build fixture's seeded checkout."),
        new(typeof(WorkerDispatchTestsSeededRepositoryFixtureGitCommitLaunchCount), "Pins commit and setup probes on an isolated worker-dispatch fixture."),
        new(typeof(WorkerDispatchTestsWorkerResultClassification), "Pins setup probes for worker-result classification fixture repositories."),
        new(typeof(WorkerGitContextInProcessRevisionTests), "Pins rev-parse and branch launches for worker context revision lookups and targeted fallbacks."),
        new(typeof(WorkerGitContextSingleStatusTests), "Pins the status and diff command shape of a worker's changed-file query."),
        new(typeof(WorkerResultClassificationFixtureSetupBudgetTests), "Bounds construction and copying of classification fixtures across test cases."),
        new(typeof(WorkerTargetRepositoryFactsParityTests), "Counts git launches during dispatch preparation to prove typed target facts replace the branch, HEAD and main-identity reads."),
        new(typeof(WorkTreeInProcessConfirmationTests), "Pins fallback launch counts for individual worktree-location confirmations."),
        new(typeof(WorktreeChangeSetConfigKeyParityTests), "Checks probe routing for a change-set read under specific Git configuration overrides."),
        new(typeof(WorktreeChangeSetConfigRelevanceTests), "Checks Git fallback routing for individual configuration cases in an isolated worktree digest fixture."),
        new(typeof(WorktreeChangeSetFallbackTests), "Checks the status fallback and permitted tree-list probes for a single change-set read."),
        new(typeof(WorktreeChangeSetLaunchCountTests), "Pins cold and warm lookup probes for a single worktree digest."),
        new(typeof(WorktreeChangeSetParityTests), "Checks that modeled change-set reads agree with Git and issue only permitted tree-list probes."),
        new(typeof(WorktreeDirtyTreeEquivalenceTests), "Pins the commands used by a modeled dirty-tree digest and its oracle."),
        new(typeof(WorktreeDirtyTreeFallbackTests), "Pins the allowed commands for individual dirty-tree fallback shapes."),
        new(typeof(WorktreeDirtyTreeLaunchBudgetTests), "Pins the ls-tree and status launch shapes of individual dirty-tree checks."),
        new(typeof(WorktreeRootIgnoredInProcessTests), "Checks that a root-level ignore lookup resolves without starting Git."),
        new(typeof(WorktreeScanCacheTests), "Checks that routed status reads within a single tick reuse the scan without launching Git status."),
        new(typeof(WorktreeChangeSetScannerDeadlineTests), "Checks that an in-budget scan matches the original digest without invoking the Git fallback."),
        new(typeof(WorktreeSetupTemplateEquivalenceTests), "Pins update-index refreshes and setup probes for worktree template copies."),
        new(typeof(WorktreeStatusScannerDeclineFallbackTests), "Checks routing after a status scanner decline or deadline, including whether the fallback starts."),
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
    }

    [Fact]
    public void PreTesterEntriesMatchSharedLaunchBudgetList()
    {
        Assert.Equal(LaunchBudgetGuardClasses.Entries.ToArray(), PreTesterLaunchBudgetGuardClasses.Entries.ToArray());

        var root = VerifiedRepositoryRoot.Find();
        var names = LaunchBudgetGuardClasses.Entries.Select(entry => entry.TestClass).ToArray();
        var resolution = DeveloperDeferredTestSelections.ResolveNames(root, names, requireUniqueSourceFile: true);
        Assert.Empty(resolution.NotRun);
        var inventory = AcceptanceTestClassSourceScanner.ScanProject(root, $"tests/{ProjectName}/{ProjectName}.csproj");
        foreach (var name in names)
        {
            var resolved = Assert.Single(resolution.Selections, selection => selection.TestClass == name);
            Assert.Equal(ProjectName, resolved.TestProject);
            Assert.Single(inventory, test => test.FullName.Split('.', '+')[^1] == name);
        }
    }

    [Theory]
    [InlineData("Fact", "new Recording().Close(\"status\");")]
    [InlineData("Fact", "new Recording().AssertRevParseCount(0);")]
    [InlineData("Fact", "Seed.AssertSetupLaunches(default);")]
    [InlineData("Fact", "Assert.Equal(0, row.GetProperty(\"git_launches\").GetInt32());")]
    [InlineData("Fact", "var launches = row.GetProperty(\"git_launches\").GetInt32(); Assert.Equal(0, launches);")]
    [InlineData("CeilingFact", "Seed.AssertSetupLaunches(default);")]
    public void SharedHelperOrTimingCeilingIsReportedByClassName(string attribute, string assertion)
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "Tests.cs"), $$"""
                using System.Text.Json;
                public class SyntheticCeiling
                {
                    [{{attribute}}] public void ChecksTheCeiling() => Wrapper.Check(default);
                }
                public class SiblingTests
                {
                    [Fact] public void JustObserves(JsonElement row)
                    {
                        _ = row.GetProperty("git_launches").GetInt32();
                        new OtherRecording().Close("status");
                    }
                }
                """);
            File.WriteAllText(Path.Combine(root, "Helpers.cs"), $$"""
                using System.Text.Json;
                internal class ParentFactAttribute : FactAttribute { }
                internal sealed class CeilingFactAttribute : ParentFactAttribute { }
                internal static class Wrapper
                {
                    internal static void Check(JsonElement row) { {{assertion}} }
                }
                internal sealed class Recording
                {
                    internal void Close(string verb) => Assert.Equal(1, Read().Launches);
                    internal void AssertRevParseCount(int expected)
                    {
                        GitLaunchDelta delta = Read();
                        Assert.Equal(expected, delta.Launches);
                    }
                    private static GitLaunchDelta Read() => new(1);
                }
                internal sealed class OtherRecording
                {
                    internal void Close(string verb) { }
                }
                internal static class Seed
                {
                    internal static void AssertSetupLaunches(FixtureGitLaunchBudget.Launches counts) =>
                        Assert.Equal(1, counts.Total);
                }
                internal static class FixtureGitLaunchBudget
                {
                    internal sealed record Launches(int Total);
                }
                internal sealed record GitLaunchDelta(int Launches);
                """);

            var unclassified = Unclassified(FindCeilingClasses(root), RegisteredClassNames(), ExemptedClassNames());
            Assert.StartsWith("SyntheticCeiling (", Assert.Single(unclassified));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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
        var trees = DeveloperDeferredTestSelections.EnumerateSourceFiles(sourceRoot).Select(ParseSource).ToArray();
        Assert.NotEmpty(trees);
        var shared = SharedTestSourcesCompilation.Base;
        var testAssemblyPath = typeof(LaunchBudgetGuardClassificationArchitectureTests).Assembly.Location;
        var compilation = shared.WithReferences(shared.References.Where(reference => reference.Display != testAssemblyPath))
            .AddSyntaxTrees(trees);
        var models = trees.ToDictionary(tree => tree, tree => compilation.GetSemanticModel(tree));
        var fact = compilation.GetTypeByMetadataName("Xunit.FactAttribute")
            ?? throw new InvalidOperationException("Cannot resolve xUnit test attributes for the Git launch budget scan.");
        var declarations = trees.SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .ToArray();
        var testClasses = declarations.Where(declaration => DeclaresTest(declaration, models[declaration.SyntaxTree], fact))
            .Select(declaration => (declaration.SyntaxTree, declaration.Span)).ToHashSet();
        var helperCalls = FindCeilingHelperCalls(trees, models);

        return declarations.GroupBy(QualifiedName, StringComparer.Ordinal)
            .Where(parts => parts.Any(part => testClasses.Contains((part.SyntaxTree, part.Span))))
            .Select(parts => (parts.Key, Marker: parts.Select(part => FindMarker(part, testClasses, helperCalls))
                .FirstOrDefault(marker => marker is not null)))
            .Where(match => match.Marker is not null)
            .Select(match => new CeilingClass(match.Key, match.Marker!))
            .ToArray();
    }

    private static SyntaxTree ParseSource(string path)
    {
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path);
        var error = tree.GetDiagnostics().FirstOrDefault(item => item.Severity == DiagnosticSeverity.Error);
        if (error is not null)
            throw new InvalidDataException($"Cannot inspect Git launch budget test source '{path}'. {error}");

        return tree;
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

    private static bool DeclaresTest(ClassDeclarationSyntax declaration, SemanticModel model, INamedTypeSymbol fact) =>
        declaration.Members.OfType<MethodDeclarationSyntax>().SelectMany(method => method.AttributeLists)
            .SelectMany(list => list.Attributes).Any(attribute => IsFact(attribute, model, fact));

    private static bool IsFact(AttributeSyntax attribute, SemanticModel model, INamedTypeSymbol fact)
    {
        var attributeType = (model.GetSymbolInfo(attribute).Symbol as IMethodSymbol)?.ContainingType;
        for (var type = attributeType; type is not null; type = type.BaseType)
            if (SymbolEqualityComparer.Default.Equals(type, fact))
                return true;
        return false;
    }

    // A helper can enforce the ceiling for a caller in another file or another test class.
    // Start from census, fixture-budget or asserted timing-row markers and follow bound
    // calls back to callers. The visited set also stops recursive helper chains.
    private static Dictionary<(SyntaxTree Tree, TextSpan Span), string> FindCeilingHelperCalls(
        SyntaxTree[] trees, IReadOnlyDictionary<SyntaxTree, SemanticModel> models)
    {
        var roots = trees.Select(tree => tree.GetRoot()).ToArray();
        var callsByName = roots.SelectMany(root => root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            .ToLookup(call => CallName(call.Expression), StringComparer.Ordinal);
        var helpers = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var pending = new Queue<IMethodSymbol>();
        var matches = new Dictionary<(SyntaxTree, TextSpan), string>();

        void AddHelper(MethodDeclarationSyntax method)
        {
            if (models[method.SyntaxTree].GetDeclaredSymbol(method) is IMethodSymbol symbol && helpers.Add(symbol))
                pending.Enqueue(symbol);
        }

        foreach (var method in roots.SelectMany(root => root.DescendantNodes().OfType<MethodDeclarationSyntax>()))
        {
            var names = method.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Select(name => name.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
            if (names.Contains("GitLaunchDelta") || UsesFixtureBudget(method, names) || HasTimingRowCeiling(method))
                AddHelper(method);
        }

        while (pending.TryDequeue(out var helper))
        {
            foreach (var call in callsByName[helper.Name])
            {
                if (models[call.SyntaxTree].GetSymbolInfo(call).Symbol is not IMethodSymbol invoked ||
                    !SymbolEqualityComparer.Default.Equals((invoked.ReducedFrom ?? invoked).OriginalDefinition, helper))
                    continue;

                matches[(call.SyntaxTree, call.Span)] = $"{helper.ContainingType.Name}.{helper.Name}";
                if (call.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault() is { } caller)
                    AddHelper(caller);
            }
        }

        return matches;
    }

    private static string CallName(ExpressionSyntax expression) => expression switch
    {
        SimpleNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        _ => ""
    };

    // Count a sidecar field read when a test asserts on the read or on the local it initializes.
    private static bool HasTimingRowCeiling(MethodDeclarationSyntax method)
    {
        var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>();
        foreach (var read in calls.Where(call => CallName(call.Expression) == "GetProperty" &&
            call.ArgumentList.Arguments is [{ Expression: LiteralExpressionSyntax field }] &&
            field.Token.ValueText == "git_launches"))
        {
            if (read.Ancestors().OfType<InvocationExpressionSyntax>().Any(IsBoundAssertion))
                return true;
            if (read.Ancestors().OfType<VariableDeclaratorSyntax>().FirstOrDefault() is { } local &&
                calls.Where(IsBoundAssertion).Any(assertion => assertion.ArgumentList.DescendantNodes()
                    .OfType<IdentifierNameSyntax>().Any(name => name.Identifier.ValueText == local.Identifier.ValueText)))
                return true;
        }

        return false;
    }

    private static bool IsBoundAssertion(InvocationExpressionSyntax call) =>
        call.Expression is MemberAccessExpressionSyntax access &&
        access.Expression.GetLastToken().ValueText == "Assert" &&
        access.Name.Identifier.ValueText is "Equal" or "InRange" or "True";

    private static bool UsesFixtureBudget(SyntaxNode declaration, HashSet<string> identifiers) =>
        identifiers.Contains("FixtureGitLaunchBudget") || (identifiers.Contains("Measure") && declaration.Ancestors()
            .SelectMany(node => node.ChildNodes().OfType<UsingDirectiveSyntax>())
            .Any(directive => directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) &&
                directive.Name?.GetLastToken().ValueText == "FixtureGitLaunchBudget"));

    // Census deltas, shared probe counters and recorder constructors mark real launch measurements.
    // Heavy-fixture baselines mark aggregate bounds. The class suffix also covers bespoke verb budgets.
    // Worktree digest tests can assert directly on the shared fixture's captured Launches collection.
    private static string? FindMarker(ClassDeclarationSyntax declaration, HashSet<(SyntaxTree Tree, TextSpan Span)> testClasses,
        Dictionary<(SyntaxTree Tree, TextSpan Span), string> helperCalls)
    {
        if (declaration.Identifier.ValueText.EndsWith("LaunchBudgetTests", StringComparison.Ordinal))
            return "LaunchBudgetTests class suffix";

        // Nested helpers can hold a class's budget assertions. Nested tests are scanned as their own classes.
        var nodes = declaration.DescendantNodes(node => node is not ClassDeclarationSyntax nested ||
            nested == declaration || !testClasses.Contains((nested.SyntaxTree, nested.Span))).ToArray();
        var identifiers = nodes.OfType<IdentifierNameSyntax>().Select(node => node.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);
        if (identifiers.Contains("GitLaunchDelta")) return "GitLaunchDelta";
        if (identifiers.Contains("CountGitProbeLaunches")) return "CountGitProbeLaunches";
        if (UsesFixtureBudget(declaration, identifiers)) return "FixtureGitLaunchBudget";
        if (nodes.OfType<MemberAccessExpressionSyntax>().Any(access =>
            access.Expression.GetLastToken().ValueText == "HeavyFixtureGitLaunchBoundCheck" &&
            access.Name.Identifier.ValueText == "Baselines"))
            return "HeavyFixtureGitLaunchBoundCheck.Baselines";
        if (nodes.OfType<ObjectCreationExpressionSyntax>().Any(creation =>
            creation.Type.GetLastToken().ValueText is "GitLaunches" or "PrepGitLaunches"))
            return "Git launch recorder construction";
        if (identifiers.Contains("WorktreeTreeDigestFixture") && identifiers.Contains("Launches"))
            return "WorktreeTreeDigestFixture.Launches";
        if (nodes.OfType<MethodDeclarationSyntax>().Any(HasTimingRowCeiling))
            return "asserted git_launches timing row";
        foreach (var call in nodes.OfType<InvocationExpressionSyntax>())
            if (helperCalls.TryGetValue((call.SyntaxTree, call.Span), out var marker))
                return marker;
        return null;
    }
}
