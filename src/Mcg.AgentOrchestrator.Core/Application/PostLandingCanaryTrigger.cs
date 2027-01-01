namespace Mcg.AgentOrchestrator.Core;

public sealed record PostLandingCanaryTriggerResult(IReadOnlyList<string> TriggeringPaths)
{
    public bool ShouldRun => TriggeringPaths.Count > 0;
}

public sealed record AcceptanceEngineOwnedSurface(
    string Name,
    IReadOnlyList<string> PathPrefixes);

public static class AcceptanceEngineSurfaceRegistry
{
    // This is the ownership contract for the acceptance engine. Adding a collaborator
    // requires extending this registry, which also makes it canary-triggering.
    public static IReadOnlyList<AcceptanceEngineOwnedSurface> Surfaces { get; } =
    [
        new("acceptance-verifier", [
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier",
            // VSTest output completeness is reached through the verifier's no-build preflight.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/VstestOutputCompletenessProbe",
            // Selection coverage is reached through the verifier's telemetry collaborator.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceSelectionCoverageInspector",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceManifestChecks",
            // Remote routing is reached through FocusedEvidenceLaneExecution.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteFirstFocusedEvidence",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteFocusedEvidenceShadow",
            // The SSH handle observes runner starts for the remote lane coordinator.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SshRemoteLaneHandle",
            // Observed skipped-selection coverage is reached through the verifier and its inspector.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceAllSkipped",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceTraitExcludedSelection",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceTraitExclusionDiscovery",
            // Declaration facts are reached through trait-exclusion discovery.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceUsingDirectiveFact",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceAttributeUsageFact",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceDeclaredMethodFact",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceTypeShapeFact",
            // Rust evidence planning is reached through the focused request resolver.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RustNextestFocusedEvidence",
            // Cleanup evidence is reached through the independently owned failure-cause adjudicator.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceAssemblyCleanupEvidence",
            // Missing-tool signatures are reached through the independently owned failure-cause adjudicator.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceMissingToolClassifier",
            // Timeout probe evidence is reached through the independently owned partition verdict cache.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceTimedOutProbeEvidence",
            // Membership, expansion and packing are reached through the infrastructure lane resolver.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneMembership",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceBalancedLaneExpander",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceBalancedLanePacker",
            // Class discovery is reached through the independently owned test inventory source.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceTestClassSourceScanner",
            // Class history is reached through the lane resolver and balanced lane plan writer.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceClassDurationHistoryStore",
            // The process invoker and test context are reached indirectly through AcceptanceProcessRunner.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceCheckProcessInvoker",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceProcessTestContext",
            // Process helpers are reached through the independently owned acceptance process invoker.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceCommandProcessIdentityTracker",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceSdkConsoleRule",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/CaptureLimitStop",
            // Capture drain and file helpers are reached through the process invoker and capture custody.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceCaptureDrain",
            // Command-line validation is reached through the acceptance shell process builder.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceCmdCommandLineLimit",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/CommandLineTooLongException",
            // Stall policy is reached through the command summary and stall monitor.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneStallPolicy",
            // Budget arithmetic is reached indirectly through the lane check timeout resolver.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneTimeoutBudget",
            "src/Mcg.AgentOrchestrator.Execution/Processes/TempRootApparatusLossReceipts",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceSharedApparatusInvalidation",
            "src/Mcg.AgentOrchestrator.Execution/Processes/AcceptanceTempRootNames",
            "src/Mcg.AgentOrchestrator.Execution/Verification/AcceptanceTrxOutcomeTaxonomy",
            "src/Mcg.AgentOrchestrator.Execution/Verification/AcceptanceTrxTestIdentityResolver",
            // These helpers are reached only through the hermetic environment owner.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceHermeticGitConfiguration",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/HermeticSystemDrive",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/HermeticToolCacheEnvironment"
        ]),
        new("test-impact-planner", ["src/Mcg.AgentOrchestrator.Core/Application/RepositoryTestImpactPlanner"]),
        new("reverse-dependency-index", [
            "src/Mcg.AgentOrchestrator.Core/Application/ReverseDependencyTestImpactReader",
            "src/Mcg.AgentOrchestrator.Core/Application/TestClassDeclarationReader"
        ]),
        new("build-environment", [
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetBuildEnvironmentManager",
            "src/Mcg.AgentOrchestrator.Execution/Processes/DotnetBuildStorageRoot",
            "src/Mcg.AgentOrchestrator.Execution/Processes/DotnetBuildStorageLayout"
        ]),
        new("change-classifier", ["src/Mcg.AgentOrchestrator.Core/Application/RepositoryChangeClassifier"]),
        new("gate-settings", [
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGateEngineSettings",
            // Pool settings are reached indirectly through the engine settings contract.
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceBalancedLanePoolSettings"
        ]),
        new("test-coverage-invariant", ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/TestCoverageInvariant"]),
        new("base-build-cache", ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetBaseBuildCache"]),
        new("gate-heartbeats", [
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateHeartbeatArtifacts",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateHeartbeatOwner",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateHeartbeatLockHolderProjection"
        ]),
        new("attempt-artifact-custody", ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceAttemptArtifactCustody"]),
        new("acceptance-collaborators", [
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceArtifactFileNames",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceAssemblyCleanupAttribution",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceAttributionLaneScope",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceBalancedLaneLayout",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceBalancedLanePlanWriter",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceBareCommandResolver",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceCheckCommandBuilder",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceCommandResultSummary",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceContainedGenerationBaseline",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceFailureAttributionPlanner",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceFailureClassifications",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceFailureTimeline",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceFileExistsCheck",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceFocusedRunBinding",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGateCancellationMonitor",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGateIntegrityNormalizer",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGateLanePlan",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGateLanePlanPublisher",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGateLaneProgress",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGatePhaseAccounting",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGateProgressReporter",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGateShardCancellation",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/InfrastructureShardResources",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGitScalarResolver",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceGitTextResolver",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceHermeticEnvironment",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceHostTestSettings",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceIdenticalTreeReuseRule",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceInfrastructureLaneResolver",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceInvocationEvidenceProvenance",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneCheckTimeout",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneDurationStore",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneEarlyStop",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneRerunAttribution",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneRerunEvidence",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneResultsDirectory",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneSortEstimate",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneStackReport",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneTestFailureRerun",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneTimeoutStackCapture",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaneWaitObservation",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceLaunchLockSummary",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceManifestLocator",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceManifestOmittedChecks",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceManifestPartitionEquivalence",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceMtpFailureOutput",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceNormalizedTestResultEvidence",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceOverlappedCheckRunner",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceOwnerProtectedFingerprint",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceOwnerResultsRoot",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptancePartitionVerdictCache",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptancePartitionVerdictCache.Authority",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptancePartitionVerdictCache.MissReasons",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptancePartitionVerdictCache.RemoteLaneIdentity",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptancePhaseElapsedSummary",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptancePolicyShardPlanner",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptancePolicyShardPlanner.CandidateTree",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceProcessRequest",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceProcessRunner",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceProjectTopologySource",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceRetryEvidenceRetentionFailure",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceRetryReceiptFailure",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceRunExecutionContext",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceSelectedExecutionPlan",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceSelectedExecutionSession",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceShardConcurrencyBudget",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceSourceMutation",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceStartupContractValidator",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceStreamCleanupLedger",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceStructuralCoverageEvaluator",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceStructuralCoveragePartitionPlan",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceTestInventorySource",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceTestTelemetryResolver",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceTestSourceResolver",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceVerificationResult",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceWholeProjectCheck",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceWithinAttemptRerunEvidence",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/BuildReceiptLedger",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/BuildReceiptSite",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/CandidateRerunCheckClassifier",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/CrosswalkAcceptanceCheck",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DeclaredTestProjectInventory",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetStructuralCoverageDiscovery",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/DotnetTestCheckTranslator",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/EffectiveAcceptanceManifestIdentity",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceCoverage",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceMethodResolver",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceOverflowPacker",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceRequestResolver.BooleanPlanning.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceRequestResolver.UmbrellaDeclaration.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateChildReapSeam",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateHeartbeatContext",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateHeartbeatRunClass",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateHeartbeatRuntime",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateLaneBaselineStore",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateLaneOfferOutcomeCollector",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateLaneReceiptLedger",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/LaneSchedulingSummary",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/LaneSlotTimingReader",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/LocalAdmissionOrder",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/PriorFailureLaneResolver",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateLaneSlowdownDiff",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateLoadContextProbe",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateReplayReceipt",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateShardLaneClass",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateShardPermitPool",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateShardPermitPool.Priority",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateShardWaiterMarkers",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateToolResolutionPreflight",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateWorktreeStatusReader",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateWorktreeTrackedPaths",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoPackageFocusedEvidence",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoTestJsonGateReceipt",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceBuildLockRemediation",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.CandidateIdentity.cs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/HeavyFixtureGitLaunchBoundCheck",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/ImpactReplayChangedSupportFileSummary",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/JunitCommandAcceptanceCheck",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/JunitCommandEnvironmentInputs",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/MainBaselineDiscoveryCache",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/ManifestScopedImpactPlan",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/MemberDeclaredTestRemovals",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/MissingAcceptanceManifestException",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/NegativeControlRevertPaths",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/OwnerProtectedConfigurationPolicy",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/PolicyTestCheckStackDispatch",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteExecutorHealthLedger",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneCandidateIdentity",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneCoordinator",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneEarlyOffer",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneExecutor",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneExecutorConfiguration",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneFailureHistory",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneNameDurationHistory",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneOfferHistoryReader",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneOfferPlan",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneOfferPolicy",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneOccupancyHeartbeat",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneTakeover",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/ShadowStartGateStep",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SoloAcceptanceFailureEvidence",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SourceArmCustodyTransitions",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SourceSizeRatchetPreflight",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SshRemoteLaneExecutor",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/StateEffectProposals",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/StructuralCoverageFailureDetail",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/StructuralCoverageFailureMessage",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/StructuralCoveragePermitWait",
            "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/VstestAcceptanceResultEvidence"
        ]),
        new("post-landing-canary", [
            "src/Mcg.AgentOrchestrator.App/Orchestration/PostLandingCanary",
            "src/Mcg.AgentOrchestrator.Core/Application/PostLandingCanaryTrigger",
            "tests/canary-fixture"
        ]),
        new("acceptance-manifest", ["config/acceptance-manifest.json"])
    ];
}

public static class PostLandingCanaryTrigger
{
    // Built-ins are intentionally not replaceable by configuration. The canary must still
    // notice a change that breaks the classifier or the configuration used by the gate.
    public static IReadOnlyList<string> EnginePathPrefixes { get; } =
        AcceptanceEngineSurfaceRegistry.Surfaces
            .SelectMany(surface => surface.PathPrefixes)
            .ToArray();

    public static PostLandingCanaryTriggerResult Evaluate(
        IEnumerable<string> changedFiles,
        IReadOnlyList<string>? additionalPathPrefixes = null)
    {
        ArgumentNullException.ThrowIfNull(changedFiles);

        var prefixes = EnginePathPrefixes
            .Concat(additionalPathPrefixes ?? [])
            .Select(Normalize)
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var triggeringPaths = changedFiles
            .Select(Normalize)
            .Where(path => path.Length > 0)
            .Where(path => prefixes.Any(prefix => IsPathPrefix(prefix, path)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new PostLandingCanaryTriggerResult(triggeringPaths);
    }

    private static bool IsPathPrefix(string prefix, string path) =>
        path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(prefix.EndsWith('/') ? prefix : prefix + "/", StringComparison.OrdinalIgnoreCase) ||
        (!Path.HasExtension(prefix) &&
         path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static string Normalize(string path) =>
        (path ?? string.Empty).Replace('\\', '/').Trim().TrimStart('/');
}
