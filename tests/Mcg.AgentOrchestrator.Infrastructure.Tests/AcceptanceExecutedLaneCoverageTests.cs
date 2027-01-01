using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: immutable manifest, fixture and source reads; no history, git or test hosts.
[LiveTreeStructural]
public sealed class AcceptanceExecutedLaneCoverageTests
{
    [Theory]
    [InlineData(false, "Synthetic.RetainedTests: []")]
    [InlineData(true, "Synthetic.RetainedTests: [first, second]")]
    public void Coverage_MissingOrDuplicateSelection_ReportsClassAndOwners(bool duplicate, string expected)
    {
        AcceptanceTestClassDescriptor[] classes = [new("Synthetic.RetainedTests", null)];
        AcceptanceTestLane[] lanes = duplicate
            ? [new("first", "FullyQualifiedName~RetainedTests"), new("second", "FullyQualifiedName~RetainedTests")]
            : [];

        Assert.Equal(expected, Assert.Single(CoverageErrors(lanes, classes)));
    }

    [Fact]
    public void CandidatePlanCoversItsDiscoveredClassesExactlyOnce()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var classes = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root);
        var lanes = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, root).Lanes;
        Assert.NotEmpty(classes);
        Assert.Empty(CoverageErrors(lanes, classes));
        Assert.StartsWith("Balanced ", Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(ReverseDependencyEvidenceGateClassEquivalenceTests).FullName!)).Name, StringComparison.Ordinal);
        Assert.StartsWith("Balanced ", Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(ReverseDependencyEvidenceGateClassPredicateTests).FullName!)).Name, StringComparison.Ordinal);
        Assert.StartsWith("Balanced ", Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(AcceptanceMainVerificationFullVerificationOnlyTests).FullName!)).Name, StringComparison.Ordinal);
        var focusedExclusionLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(FocusedEvidenceFullVerificationOnlyExclusionTests).FullName!));
        Assert.StartsWith("Balanced ", focusedExclusionLane.Name, StringComparison.Ordinal);

        var censusGuardLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(DotnetBuildLeaseCensusTests).FullName!));
        Assert.StartsWith("Balanced ", censusGuardLane.Name, StringComparison.Ordinal);
        var parallelEvidenceLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(PreTesterParallelLaneEvidenceTests).FullName!));
        Assert.StartsWith("Balanced ", parallelEvidenceLane.Name, StringComparison.Ordinal);
        var notificationLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(BoundNotificationModelTests).FullName!));
        Assert.StartsWith("Balanced ", notificationLane.Name, StringComparison.Ordinal);
        foreach (var probe in new[]
        {
            typeof(DotnetBuildLeaseSerializationNegativeControlTests),
            typeof(DotnetBuildLeaseSerializationNegativeControlTests.DotnetBuildSlotsPeerProbe)
        })
        {
            var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, probe.FullName!));
            Assert.StartsWith("DotnetBuildSlots ", lane.Name, StringComparison.Ordinal);
        }

        foreach (var readerTest in new[] { typeof(CommitPairChangedPathsReaderParityTests),
            typeof(CommitPairChangedPathsReaderDeclineTests), typeof(CommitPairSiteRoutingTests),
            typeof(CommitAncestryReaderTests), typeof(RegisteredWorktreeSnapshotTests) })
        {
            var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, readerTest.FullName!));
            Assert.StartsWith("Balanced ", lane.Name, StringComparison.Ordinal);
        }

        var testAssembly = typeof(DotnetBuildSlotsCollection).Assembly;
        foreach (var entry in DotnetBuildLeaseCensusTests.ReadRepositoryCensus(root))
        {
            if (entry.TookLease || testAssembly.GetType(entry.ClassName) is null)
                continue;

            var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, entry.ClassName));
            Assert.StartsWith("Balanced ", lane.Name, StringComparison.Ordinal);
        }

        const string handoff = "Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorBatchLoopTestsSelfHandoff";
        Assert.DoesNotContain(classes, test => test.FullName == handoff);
        // The residual filter matches every name outside the root assembly's census.
        var residual = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, handoff));
        Assert.Equal(settings.BalancedLanePool!.ResidualLaneName, residual.Name);
        var conductor = Assert.Single(settings.DeclaredDotnetTestChecks,
            check => check.Project == DeclaredTestProjectCatalog.ConductorPath);
        Assert.Equal("conductor tests", conductor.Name);
        Assert.Equal("mtp", conductor.Runner);
        Assert.Contains("host:DotnetBuildSlotsHostOnly", conductor.ExclusiveResourceKeys);
        Assert.Contains("xunit:DotnetBuildSlots", conductor.ExclusiveResourceKeys);
        var moved = AcceptanceTestClassSourceScanner.ScanProject(root, DeclaredTestProjectCatalog.ConductorPath);
        Assert.Single(moved, test => test.FullName == handoff);
        (string Class, string Lane)[] movedHandoffClasses =
        [
            ("Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorSelfHandoffPolicyTests", "Balanced "),
            ("Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorSelfHandoffBatchNameEnvTests", "EnvMutation "),
            ("Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorSelfHandoffRealProcessTests", "ProcessSpawningSerialized "),
            ("ConductorLoopHandoffWindowsStdoutInheritanceTests", "ProcessSpawningSerialized "),
            ("ConductorLoopHandoffWindowsSuppressionFailureTests", "ProcessSpawningSerialized "),
            ("ConductorLoopHandoffWindowsBreakawayFallbackTests", "ProcessSpawningSerialized ")
        ];
        foreach (var (testClass, expectedLane) in movedHandoffClasses)
        {
            var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, testClass));
            Assert.StartsWith(expectedLane, lane.Name, StringComparison.Ordinal);
        }

        var drainCapLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, "ConductorBatchLoopTestsSelfHandoffDrainCap"));
        Assert.StartsWith("Balanced ", drainCapLane.Name, StringComparison.Ordinal);
        var adjudicationLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(AdjudicationFocusedEvidenceReceiptResolutionTests).FullName!));
        Assert.StartsWith("Balanced ", adjudicationLane.Name, StringComparison.Ordinal);
        Assert.StartsWith("Balanced ", Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(AcceptanceImpactEscapedFailureReplayTests).FullName!)).Name, StringComparison.Ordinal);
        foreach (var balancedTest in new[]
                 {
                     typeof(TerminalGoalDispatchableDesyncTickTests).FullName!,
                     typeof(ReviewFindingScopeGrantRouteTests).FullName!,
                     typeof(AuthorBriefDraftPinnedTestScopeTests).FullName!,
                     typeof(ProjectIdleStopMonitorTests).FullName!, typeof(ProjectFleetRollingRestartTests).FullName!,
                     typeof(RemoteExecutorDiagnosticToolsTests).FullName!, "ConductorExecutorDiagnosticToolsEventTests"
                 })
        {
            var lane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(lanes, balancedTest));
            Assert.StartsWith("Balanced ", lane.Name, StringComparison.Ordinal);
        }
        var forcedStopLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, "ConductorSupervisorForcedStopSparesGateTests"));
        Assert.StartsWith("ProcessSpawning ", forcedStopLane.Name, StringComparison.Ordinal);
        var imageAccountingLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(GateJobImageAccountingTests).FullName!));
        Assert.StartsWith("ProcessSpawning ", imageAccountingLane.Name, StringComparison.Ordinal);
        var slowVisitLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, "ConductorBatchLoopTestsSlowGoalVisitRecord"));
        Assert.StartsWith("Balanced ", slowVisitLane.Name, StringComparison.Ordinal);
        var wakeDecisionLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, "ConductorBatchLoopTestsWakeSweepDecisionPersistence"));
        Assert.StartsWith("Balanced ", wakeDecisionLane.Name, StringComparison.Ordinal);
        var heldVisitReuseLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, "ConductorHeldVisitReuseTests"));
        Assert.StartsWith("Balanced ", heldVisitReuseLane.Name, StringComparison.Ordinal);
        var heldVisitSkipPathLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, "ConductorHeldVisitSkipPathServiceTests"));
        Assert.StartsWith("Balanced ", heldVisitSkipPathLane.Name, StringComparison.Ordinal);
        var methodSelectorLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(MtpTestRunnerScriptTestsMethodSelectors).FullName!));
        Assert.StartsWith("Balanced ", methodSelectorLane.Name, StringComparison.Ordinal);
        var closureShapeLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(MtpTestRunnerClosureShapeTests).FullName!));
        Assert.StartsWith("Balanced ", closureShapeLane.Name, StringComparison.Ordinal);
        var zeroSelectionLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(SoloRepairZeroSelectionTests).FullName!));
        Assert.StartsWith("Balanced ", zeroSelectionLane.Name, StringComparison.Ordinal);
        var regateLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(MergeTrainRegateEvidenceBindingTests).FullName!));
        Assert.StartsWith("Balanced ", regateLane.Name, StringComparison.Ordinal);
        var rerunLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(SoloRepairCandidateRerunRouteTests).FullName!));
        Assert.StartsWith("Balanced ", rerunLane.Name, StringComparison.Ordinal);
        var unresolvedLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(SoloRepairUnresolvedCandidateRouteTests).FullName!));
        Assert.StartsWith("Balanced ", unresolvedLane.Name, StringComparison.Ordinal);
        var attributionLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(SoloRepairAttributionHoldOwnerTests).FullName!));
        Assert.StartsWith("Balanced ", attributionLane.Name, StringComparison.Ordinal);
        var leaseFirstPollLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(RemoteLaneLeaseFirstPollMissTests).FullName!));
        Assert.StartsWith("Balanced ", leaseFirstPollLane.Name, StringComparison.Ordinal);
        var completionBuildDeadlineLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(CompletionBuildDeadlineSizingTests).FullName!));
        Assert.StartsWith("Balanced ", completionBuildDeadlineLane.Name, StringComparison.Ordinal);
        var heldProviderLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(HeldProviderLaunchGateTests).FullName!));
        Assert.StartsWith("Balanced ", heldProviderLane.Name, StringComparison.Ordinal);
        var launchCallerGuardLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(DispatchLaunchCallerGuardTests).FullName!));
        Assert.StartsWith("Balanced ", launchCallerGuardLane.Name, StringComparison.Ordinal);
        var operatorVerdictLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(OperatorEvidenceWaitVerdictAnswerTests).FullName!));
        Assert.StartsWith("Balanced ", operatorVerdictLane.Name, StringComparison.Ordinal);
        var reviewerMainIntegrationLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(ReviewerEvidenceMainIntegrationTests).FullName!));
        Assert.StartsWith("Balanced ", reviewerMainIntegrationLane.Name, StringComparison.Ordinal);
        var checkoutParityLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(InProcessGitFunnelCheckoutRepositoryStateParityTests).FullName!));
        Assert.StartsWith("Balanced ", checkoutParityLane.Name, StringComparison.Ordinal);
        var repositoryStateCauseLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(InProcessGitFunnelRepositoryStateCauseParityTests).FullName!));
        Assert.StartsWith("Balanced ", repositoryStateCauseLane.Name, StringComparison.Ordinal);
        var shardPlanFeedLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(MainVerificationShardPlanFeedTests).FullName!));
        Assert.StartsWith("Balanced ", shardPlanFeedLane.Name, StringComparison.Ordinal);
        var unrunnableClassProofLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(MainVerificationUnrunnableClassProofTests).FullName!));
        Assert.StartsWith("Balanced ", unrunnableClassProofLane.Name, StringComparison.Ordinal);
        var shardDeadlineBoundLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(MainVerificationShardDeadlineBoundTests).FullName!));
        Assert.StartsWith("Balanced ", shardDeadlineBoundLane.Name, StringComparison.Ordinal);
        var unavailableBaselineLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(FindingUnavailableBaselineRoutingTests).FullName!));
        Assert.StartsWith("Balanced ", unavailableBaselineLane.Name, StringComparison.Ordinal);
        var operationParityLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(GitInProgressOperationParityTests).FullName!));
        Assert.StartsWith("Balanced ", operationParityLane.Name, StringComparison.Ordinal);
        var inventoryScanLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(ContentKeyedProjectInventoryScanTests).FullName!));
        Assert.StartsWith("Balanced ", inventoryScanLane.Name, StringComparison.Ordinal);
        var revertedLandingRefileLane = Assert.Single(AcceptanceLaneMembership.LanesIncluding(
            lanes, typeof(RevertedLandingRefileIntentTests).FullName!));
        Assert.StartsWith("Balanced ", revertedLandingRefileLane.Name, StringComparison.Ordinal);
    }

    private static string[] CoverageErrors(IReadOnlyList<AcceptanceTestLane> lanes,
        IReadOnlyList<AcceptanceTestClassDescriptor> classes) =>
        classes.Select(item => (item.FullName, Owners: AcceptanceLaneMembership.LanesIncluding(lanes, item.FullName)))
            .Where(item => item.Owners.Count != 1)
            .Select(item => $"{item.FullName}: [{string.Join(", ", item.Owners.Select(lane => lane.Name))}]").ToArray();
}
