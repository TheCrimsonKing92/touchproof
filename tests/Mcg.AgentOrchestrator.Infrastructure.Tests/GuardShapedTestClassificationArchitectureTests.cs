using Mcg.AgentOrchestrator.App.Orchestration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Reads the verified checkout. The fixture uses an isolated directory and no process-wide state.
[LiveTreeStructural]
public sealed class GuardShapedTestClassificationArchitectureTests
{
    private static readonly string[] RequiredGuards =
    [
        "GuidanceTextBudgetTests",
        "StoreSchemaRegistryTests",
        "AcceptancePolicyShardPlannerLinkedSourceTests",
        "EnvMutationLaneAuditGuardTestsForLaneA",
        "ConductorBatchLoopTestsStepLedger"
    ];

    private sealed record Exemption(string TestClass, string Reason);

    // Existing checks have narrower source, fixture, or acceptance contracts than candidate-wide guard selection.
    private static readonly Exemption[] Exemptions =
    [
        new("FailureClusterRootEventDedupeTests", "Checks deduplication against Fixtures/FailureClusters/goal-events-dedupe-precheck.jsonl and the fixed report samples."),
        new("FailureClusterRoutineHoldTests", "Uses Fixtures/FailureClusters/goal-events-routine-holds.jsonl as synthetic hold input."),
        new("GoalWorktreeIsolatedDotnetTests", "Runs Invoke-IsolatedDotnet.ps1 against a probe to check artifact reuse and process cleanup."),
        new("GoalWorktreeTestsSqliteTooling", "Exercises Invoke-RepoScript.ps1 and its tooling helpers in worktree and process fixtures."),
        new("MtpTestRunnerScriptTestsBridgeCandidateBindings", "Checks the WorkerBuildScopeTool project and its dependencies against the transformed bridge fixture."),
        new("MtpTestRunnerScriptTestsTestInputPassthrough", "Reads the operator runbook and GroupedGateAttemptLegacyRestoreTests.cs to check the test input contract."),
        new("MtpTimeoutPolicySeamContainmentTests", "Checks that MtpTestRunner.psm1 confines test timeout overrides to the policy helper."),
        new("SourceSizeRatchetRetightenerTests", "Reads SourceSizeRatchet.SourcePath to check recognition of seeded file limits."),
        new("SourceSizeRatchetRetightenerTestsLowering", "Reads SourceSizeRatchet.SourcePath to check class limits and declaring file counts."),
        new("WrapperChildFlagCollisionTests", "Checks launcher scripts for collisions between wrapper parameters and child flags."),
        new("AcceptanceArtifactFileNamesTests", "Checks the filename contract in the artifact naming owner and its verifier callers."),
        new("AcceptanceAttemptPriorityTests", "Pins priority only at the named acceptance and dispatch launch boundaries."),
        new("AcceptanceCheckProcessInvokerOwnershipTests", "Checks the extracted process invoker and its specific acceptance callers."),
        new("AcceptanceCohortWorkflowTestsBlockingVerifier", "Exercises blocking-verifier cancellation and uses its fixture source to check the release contract."),
        new("AcceptanceDotnetBuildPhaseOwnershipTests", "Checks the named verifier build-phase owner and its delegation."),
        new("AcceptanceDotnetTestBatchSchedulerOwnershipTests", "Checks the named batch scheduler and scheduling integration."),
        new("AcceptanceFailureCauseAdjudicationOwnershipTests", "Checks the named failure adjudicator and verifier delegation."),
        new("AcceptanceGateHeartbeatTypesOwnershipTests", "Pins ownership of the extracted heartbeat and capture-limit types."),
        new("AcceptanceHermeticEnvironmentOwnershipTests", "Censuses hermetic launch callers for the acceptance environment contract."),
        new("AcceptanceHermeticGitConfigurationTests", "Checks the extracted hermetic Git configuration and environment callers."),
        new("AcceptanceLaneWallModelReplayAccuracyTests", "Reads a committed replay fixture to measure lane wall prediction accuracy."),
        new("AcceptanceLaunchLockSummaryTests", "Checks the extracted launch-lock summary and verifier delegation."),
        new("AcceptanceOwnerProtectedFingerprintTests", "Copies fingerprint inputs into a synthetic candidate to exercise Git validation."),
        new("AcceptanceQueueTextViewCharacterizationTests", "Pins the acceptance queue view extraction to its owner and former caller."),
        new("AcceptanceSelectedExecutionWholeProjectSessionTests", "Loads the checked-in manifest to seed a synthetic added-Core-class scheduling case."),
        new("AcceptanceShardCompletionAdjudicatorOwnershipTests", "Checks the named shard completion adjudicator and verifier delegation."),
        new("AcceptanceSourceMutationTests", "Checks the source-revert arm against the extracted mutation owner."),
        new("AcceptanceStructuralCoverageInputsOwnershipTests", "Checks the named structural coverage inputs and verifier delegation."),
        new("AcceptanceTestClassSourceScannerRepositoryBaselineTests", "Uses a real source snapshot to check source scanner metadata and ownership."),
        new("ActionableCandidateRedFailureDetailBoundaryTests", "Checks failure detail rendering ownership in the conductor and its named collaborators."),
        new("AdoptedBuildLeakScannerTests", "Checks the leak patterns against their own named fixture and tests."),
        new("AdvanceLoopTestsBlockingWorkerRelease", "Checks the blocking-worker fixture source as part of release and cancellation coverage."),
        new("AgentRosterReloadWiringBoundaryTests", "Checks the roster reload wiring in the conduct command handler."),
        new("AgentSkillDirectoryInventoryTests", "Pins the selectable skill inventory for changes under the skill directory."),
        new("ApplicationBoundaryConventionTests", "Checks application boundary conventions and the guidance that defines them."),
        new("BuildGcEnvironmentPolicyTests", "Checks build GC policy defaults and their runbook controls."),
        new("BuildPropsSourceRevisionTests", "Checks the source revision property in Directory.Build.props."),
        new("BuildRootRetentionPolicyKeyTests", "Checks the build-root retention setting and its runbook entry."),
        new("CaseStudyDocumentationContractTests", "Checks the outline of the cohort attribution case study."),
        new("CliAcceptanceBuildPermitTests", "Checks the build permit owner and its named CLI callers."),
        new("CliAcceptanceStableSlotFamilyTests", "Checks stable-slot command wiring in the acceptance driver and fixture."),
        new("CliCommandTestsExperimentCohortReading", "Checks the cohort reading contract in the operator runbook."),
        new("CliCommandTestsExperiments", "Checks experiment CLI behavior and the runbook text for alternating readings."),
        new("CliCommandTestsFindingLookup", "Checks finding lookup behavior and its specific runbook usage line."),
        new("CliCommandTestsPersistentRunnerCommands", "Checks persistent runner goal mutation wiring in the named CLI source."),
        new("CliGateCancelCommandTests", "Checks gate-cancel registration, startup routing and help."),
        new("CliHandledVerbRegistryTests", "Compares the known CLI handler case labels with the verb catalog."),
        new("CliHostExclusionsCommandTests", "Checks the source ownership of the host exclusions adapter and launch."),
        new("CliOperatorIntentRouteTestsConvention", "Checks operator intent command startup routing in Program.cs."),
        new("CliPushAdoptedCommandTests", "Checks push-adopted CLI help and command registration."),
        new("CliStableSlotDotnetCommandOwnershipTests", "Checks stable-slot dotnet option and launch ownership in the system handlers."),
        new("CliStartupSweepOutcomeRoutingTests", "Checks startup sweep routing in Program.cs and exercises the routed commands."),
        new("CliTimingRecordTests", "Checks timing output and the timing fast-path label in the root launcher."),
        new("CohortReceiptLandingLifecycleModelTests", "Checks lifecycle model states against the gate admission state machine document."),
        new("ConductorAuthorModelRoundCatalogTests", "Checks the frozen-fact procedure consumed by model-round catalog tests."),
        new("ConductorAuthorPromptFrozenFactProcedureTests", "Checks that the prompt embeds the procedure from frozen-fact-rulings.md."),
        new("ConductorBatchLoopTestsMergeTrainOldestWaiterPassBoundTests", "Checks the oldest-waiter pass bound against the gate state machine documentation."),
        new("ConductorDriverPartialLayoutTests", "Checks named conductor partials and the ownership of gate progress tokens."),
        new("ConductorExperimentFlagKeepControllerTests", "Checks the keep controller for policy writer and intent dependencies."),
        new("ConductorExperimentWatchTests", "Checks the experiment watch behavior and its runbook controls."),
        new("ConductorHostHealthConditionTests", "Checks the foreground-lock reader for inspection-only behavior."),
        new("ConductorSelfHandoffPolicyTests", "Checks the self-handoff process launch and its log-handle wiring."),
        new("ConductorSelfRelaunchTestsIsolatedArtifacts", "Exercises isolated artifact builds and inventories intermediate path lengths."),
        new("ConductorStartupPhaseWiringTests", "Checks the nine startup phases and their named wiring in the persistent runner."),
        new("ConsoleDisplayPlanDocumentTests", "Checks the baseline inventory of console views and navigation owners."),
        new("CreatedWorkspaceExecutorBoundaryTests", "Checks delegation from lifecycle entry decisions to the workspace executor."),
        new("DeliveredForReviewHoldRecognitionTests", "Checks the delivered-for-review literal and its ownership in the hold source."),
        new("DeliveredForReviewTextOwnerTests", "Checks ownership of the delivered-for-review text across the hold and console."),
        new("DeveloperDispatchIntegrationExecutorTests", "Checks the integration executor boundary and exercises conflict handling."),
        new("DispatcherProviderProbeIsolationTests", "Checks provider-probe injection in the dispatch sources and exercises isolation."),
        new("DispatchProcessHostTests", "Checks completion handling in the existing host source along with process fixtures."),
        new("DispatchReadinessAssessmentCallSiteTests", "Checks source call sites of the shared dispatch-readiness evaluator."),
        new("DispatchStartDecisionCoverageTests", "Checks policy ownership for deferred starts in ConductorDriver.cs."),
        new("DispatchStartExecutorBoundaryTests", "Checks delegation from the driver to the dispatch start executor."),
        new("DogfoodEvaluationTextViewCharacterizationTests", "Pins the dogfood evaluation view extraction to its owner and former caller."),
        new("DotnetStructuralCoverageDiscoveryOwnershipTests", "Censuses the discovery literals for the structural coverage owner."),
        new("DownstreamInvalidationMessageTests", "Checks ownership of the downstream invalidation diagnostic in production source."),
        new("EnvironmentHealthQueryCharacterizationTests", "Checks the environment health query extraction and its view wiring."),
        new("EnvironmentVariableCensusTests", "Censuses the environment variable documentation and linked allowlist and policy."),
        new("ExecutionProjectBuildClosureTests", "Checks the execution project build closure in its project files."),
        new("ExecutionTestsProjectIsolationTests", "Checks the Execution test lane project references and manifest entries."),
        new("ExitedDispatchReconciliationBoundaryTests", "Checks delegation from the driver to exited-dispatch reconciliation."),
        new("FailedGoalRecoveryExtractionTests", "Checks the extracted failed-goal recovery policy and driver call site."),
        new("FailedGoalRetryApplicationBoundaryTests", "Checks that the driver delegates retry effects to the recovery executor."),
        new("FindingLookupTextViewCharacterizationTests", "Pins the finding lookup view extraction to its owner and former caller."),
        new("FiveRolePipelineRetirementTests", "Checks documentation for the retired pipeline and its compatibility wording."),
        new("FixtureRepositoryWriterTests", "Checks the fixture writer source for unwanted launch dependencies."),
        new("FocusedEvidenceParsedRootCacheContentSharingTests", "Copies a Core test project to compare parse-cache behavior on distinct contents."),
        new("FocusedEvidenceSiblingClassResolverTests", "Uses the real verifier file to pin focused sibling resolution."),
        new("FocusedEvidenceSiblingExpansionBoundTests", "Replays the recorded sibling expansion incident using current source."),
        new("FocusedEvidenceSiblingFamilyPrefilterTests", "Compares focused sibling prefilter behavior on the current source inventory."),
        new("GateStatusRemoteWaitTests", "Checks the gate status view extraction along with remote wait fixtures."),
        new("GateTestSelectorDiagnosticContextTests", "Renders a checked-in preflight report fixture to check the selector diagnostic."),
        new("GitLaunchHardeningOwnerTests", "Censuses launch-hardening literals for ownership by GitCli."),
        new("GoalAcceptanceVerifierSizeRatchetTests", "Checks the verifier size ratchet documentation and synthetic budget cases."),
        new("GoalGitFactIndexTests", "Keeps the index factory disposal check with the Git-backed index scenarios in full acceptance."),
        new("GoalParkResolutionTests", "Censuses the park message for ownership by the extracted resolver."),
        new("GoalReopenStatusDerivationTests", "Checks goal reopen status assignments in the named lifecycle source."),
        new("GoalsPruneTextViewCharacterizationTests", "Pins the goals prune view extraction to its owner and former caller."),
        new("GoalStatusTransitionEventTests", "Checks the source call-site inventory for goal status event recording."),
        new("GoalSupervisorTextViewCharacterizationTests", "Pins the goal supervisor view extraction to its owner and former caller."),
        new("GoalSupervisorUndispatchedAdvisoryTests", "Checks the documented evidence kinds in the undispatched advisory source."),
        new("GoalTaskHistoryGoldenDocumentTests", "Compares the checked-in golden goal document with the history rendering."),
        new("GoalTextViewCharacterizationTests", "Pins the goal and task console view extraction to its named owners."),
        new("GoalWorktreeTestsGitHelperDiagnostics", "Uses the checkout root to place a temporary Git diagnostics fixture under .scratch."),
        new("PackageHelperHiddenLaunchTestsLauncherScriptTests", "Reads scripts/HiddenNativeProcess.psm1 and the package helper scripts to check hidden launches."),
        new("HeadlessRuntimeDependencyGraphTests", "Checks the headless runtime dependency direction in project files and source."),
        new("HintPrintingVerbWaitTests", "The Pre-Tester CLI surface selector runs this CLI-project test whenever CLI source changes."),
        new("ImpactReplayAttemptsFileTests", "Validates the committed replay attempts fixture and its fixture-only IDs."),
        new("IncompleteScopeRetryEvidenceBoundaryTests", "Checks the driver retry-context evidence boundary and rendering owner."),
        new("InfrastructureProductionProjectGraphTests", "Checks project references and dependency direction in the production project graph."),
        new("IntegrationBranchLiteralConventionTests", "Censuses integration branch literals and checks the documented exceptions."),
        new("JobAccountingRunIdentityEvidenceTests", "Checks identity evidence at the enumerated job-accounting source sites."),
        new("LandingDenylistTests", "Compares the checked-in landing denylist with the built-in path rules."),
        new("MergeTrainReceiptTransitionModelTests", "Replays the documented merge-train receipt state model."),
        new("MergeTrainReceiptTransitionOwnershipTests", "Checks update ownership in the named receipt transition source."),
        new("MtpTestRunnerBuildOverlapTests", "Checks node reuse and server options in the test runner scripts."),
        new(nameof(MultiRepositoryLandingRepairLaunchBudgetTests), "Validates the checked-in landing-repair census alongside the scoped launch-budget replay."),
        new("MultiRepositoryRunbookContractTests", "Checks the repair contract in the multi-repository runbook section."),
        new("NextActionCommandAdviceCharacterizationTests", "Pins the next-action advice extraction to its owner and former caller."),
        new("OperatorInboxTextViewCharacterizationTests", "Pins the operator inbox view extraction to its owner and former caller."),
        new("OperatorIntentGoalApplicationBoundaryTests", "Checks delegation at the operator intent application boundary."),
        new("OperatorIntentTextViewCharacterizationTests", "Pins the operator intent view extraction to its owner and former caller."),
        new("OrchestratorArtifactRegistryTests", "Checks the specific writers and evidence references in the artifact registry."),
        new("OwnerConsoleGoalDetailControllerBoundaryTests", "Checks the owner console goal detail controller query boundary."),
        new("OwnerConsoleKeysDocTests", "Checks the keyboard rules in the console display plan."),
        new("OwnerConsolePartialDeclarationTests", "Censuses partial declarations within the owner console."),
        new("OwnerConsolePresentationPurityTests", "Checks the owner console presentation boundary for storage and filesystem effects."),
        new("OwnerConsoleSizeCeilingTests", "Checks owner console file budgets against its ceilings."),
        new("OwnerConsoleTestsProjectIsolationTests", "Checks the OwnerConsole test lane project and manifest wiring."),
        new("OwnerEpicLoadSessionTests", "Checks the epic load session dependency boundary in the named dialog and session."),
        new("OwnerGoalDetailBoundaryTests", "Checks the formatter and query split in the owner goal detail sources."),
        new("OwnerNarratorRuleBoundaryTests", "Checks the size and dependencies of the named narrator rule source."),
        new("ParkedHydrationMeasurementArtifactTests", "Checks the hydration measurement writer path and pinned measurement fixture."),
        new("PendingLandingHoldTransitionModelTests", "Keeps the M4 runbook comparison with the pending-landing transition scenarios in full acceptance."),
        new("PendingLandingHoldTransitionOwnershipTests", "Reserves the semantic compilation of pending-landing writer sites for full acceptance."),
        new("PlannerCandidateSelectorTests", "Uses a recorded planner output as input for candidate ranking."),
        new("PlannerSamplingDispatchTests", "Uses recorded planner output and dispatch sources for sampling behavior."),
        new("PortfolioTextViewCharacterizationTests", "Pins the portfolio view extraction to its owners and former caller."),
        new("PreTesterCoupledClassSelectionsTests", "Compares marker discovery and reflection using the built test assemblies."),
        new("PreTesterGuardReferenceStoreTests", "Reads a repository guard source to exercise reference indexing and store round trips."),
        new("ProcessLaneSliceManifestTests", "Checks process lane placement in the checked-in acceptance manifest."),
        new("ProcessTreeGuiSuppressionTestsLaunchSiteCensus", "Censuses production GUI process launch sites against the native boundary."),
        new("ProgressiveReviewSteeringTests", "Censuses test alias literals against the configured catalog."),
        new("ProjectDiscoveryAdapterSelectorSourceTests", "Checks adapter selection source for copied stack-detection rules."),
        new("ProjectModeStatePathTests", "Checks the conductor source sites that write workspace gate progress."),
        new("ProjectTopologyDocumentationContractTests", "Checks the topology documentation against the project inventories."),
        new("ReadmeDistributedVerificationContractTests", "Checks the distributed verification section in README.md."),
        new("ReadOnlyDispatchIntegrationEquivalenceTests", "Checks the integration executor boundary and exercises equivalent read-only effects."),
        new("ReceiptHitMeasurementArtifactTests", "Checks the pinned receipt-hit measurement and its writer source."),
        new("RemainderPoolPlacementTests", "Checks the remainder pool partition in the acceptance manifest."),
        new("RemoteLaneExecutorExperimentFlagTests", "Checks the flag reader and controller source boundaries for policy writes."),
        new("RemoteLaneSlotTimingSidecarTests", "Checks sidecar naming in the executor lane script and its reader."),
        new("RepositoryClaudeSettingsTests", "Checks committed Claude hook settings for machine-specific paths."),
        new("RepositoryHazardAnswerKeyTests", "Checks whether the acceptance manifest covers the expected hazard keys."),
        new("RepositoryLayoutConventionTests", "Reads the repository source snapshot to check the seeded layout inventories."),
        new("RepositoryLayoutConventionsSnapshotTests", "Reads the checkout and its source snapshot to compare ordered layout violations across both overloads."),
        new("ReverseDependencyIndexScopeTests", "Exercises reverse dependency scope using exclusions from Directory.Build.props."),
        new("ReviewerBlockingFindingActorRulePromptTests", "Checks the shared blocking-finding rule in the role prompt source."),
        new("RuntimeMaintenanceOwnershipTests", "Checks runtime maintenance sweep ownership at the CLI boundary."),
        new("ScriptFixtureProcessRunnerTests", "Checks path-based PowerShell fixtures for the shared failsafe."),
        new("SelectionComputationBreakdownDocumentTests", "Validates the fixed historical selection measurement report, which does not depend on candidate source."),
        new("SoloBaselineRepairCheckLifecycleModelTests", "Replays the documented solo-baseline repair states."),
        new("SoloBaselineRepairRevisionWaitModelTests", "Keeps the M3 runbook comparison with the revision-wait transition scenarios in full acceptance."),
        new("SourceSizeLandingPreflightBoundaryTests", "Checks the named landing paths for delegation to source-size preflight."),
        new("SourceSnapshotStructureTests", "Checks the migrated source snapshot consumers and their read boundaries."),
        new("SpecClarificationKeyTests", "Censuses source literals for the clarification key owner."),
        new("StatePersistenceAndPerformanceTests", "Checks the specific persistence smoke test source for wall-clock assertions."),
        new("StorageRetentionMarkedClassParityTests", "Compares marker discovery and reflection over its own built test assembly."),
        new("StorageRetentionTestsProjectIsolationTests", "Checks the StorageRetention test lane project and manifest wiring."),
        new("SubscriptionHarnessContextFloorBaselineTests", "Compares a checked-in context floor measurement with its baseline document."),
        new("TaskIntentDispatchAdmissionTests", "Uses a recorded dispatch sample to exercise started-attempt reconciliation."),
        new("TaskStatusTransitionEventTests", "Checks the source call-site inventory for task status recording."),
        new("TaskTextViewCharacterizationTests", "Pins the task view extraction to its named owners and former callers."),
        new("TestOnlyEnablementArchitectureTests", "Censuses callers of test-only behavior against a shrink-only baseline."),
        new("TestPowerShellResolutionTests", "Checks the named test runner source for use of the shared PowerShell resolver."),
        new("TestResultSchemaContractTests", "Checks the versioned result schema against the record reader."),
        new("TouchproofLauncherTests", "Checks the exact launcher forwarder at the repository root."),
        new("VerificationCommandAdviceCharacterizationTests", "Pins verification command advice to its owner and former caller."),
        new("VerifiedGateStartExecutorBoundaryTests", "Checks gate-start delegation in the named landing and executor sources."),
        new("VerifyingAttemptExecutorBoundaryTests", "Checks attempt effect delegation in the named landing and executor sources."),
        new("WallClockEnforcementTests", "Requires built outputs for every manifest test project and runs in the local acceptance lane."),
        new("WorkerAdoptionCensusBoundaryTests", "Checks the named read-only worker adoption census and CLI boundary."),
        new("WorkerAdoptionTransferBoundaryTests", "Checks the named worker adoption transfer and CLI mutation boundary."),
        new("WorkerBuildAnalyzerPropertiesTests", "Checks analyzer settings at the worker build and executor script boundaries."),
        new("WorkerBuildCheckOutputBoundsTests", "Checks the bounded output and durable summary at the worker build helper boundary."),
        new("WorkerBuildGuidanceContractTests", "Checks the structural repair policy in worker build and operator guidance."),
        new("WorkerContextInlinePayloadTests", "Uses the repository goal brief as input for inline payload shrinking."),
        new("WorkerContextRendererDispatchPathTests", "Checks repository ingress and emitted artifact sites in context dispatch."),
        new("WorkerDispatchTestsModelSelection", "Censuses dispatch model resolution sites for catalog-aware model selection."),
        new("WorkerGuidanceDisciplineCriteriaRulesTests", "Checks acceptance-criteria guidance against the harness rule sources."),
        new("WorkerGuidanceScopeTests", "Uses repository role guidance as input for scope and artifact preservation."),
        new("WorkerHelperForwarderScriptTests", "Checks that the named worker helper forwarders perform no compilation."),
        new("WorkerMcgEnvironmentAllowlistTests", "Checks worker environment scrubbing order and its allowlist documentation."),
        new("WorkerProcessJobsTests", "Censuses worker process coverage and negative wait assertions in named test sources."),
        new("WorkerStackVerificationGuidanceWriterParityTests", "Checks the source and guidance ownership of worker verification instructions."),
        new("WorkflowDecisionCoverageRatchetTests", "Censuses undecided workflow sites against the coverage ratchet."),
        new("WorkflowDecisionExecutionRecordTests", "Checks the workflow execution record and the specific sources it credits."),
    ];

    [Fact]
    public void FiveRepeatFailureGuardsAreDiscoveredInTheirProjects()
    {
        var discovered = PreTesterLiveTreeStructuralSelections.DiscoverMarkedClasses(VerifiedRepositoryRoot.Find())
            .ToDictionary(selection => selection.TestClass, selection => selection.TestProject, StringComparer.Ordinal);

        foreach (var name in RequiredGuards)
        {
            var expectedProject = name == "GuidanceTextBudgetTests"
                ? "Mcg.AgentOrchestrator.Core.Tests"
                : "Mcg.AgentOrchestrator.Infrastructure.Tests";
            Assert.True(discovered.TryGetValue(name, out var project), $"Marker discovery omitted {name}.");
            Assert.Equal(expectedProject, project);
        }
    }

    [Fact]
    public void ExecutedLaneCoveragePinIsDiscoveredInInfrastructureProject()
    {
        var discovered = PreTesterLiveTreeStructuralSelections.DiscoverMarkedClasses(VerifiedRepositoryRoot.Find());

        var coverage = Assert.Single(discovered,
            selection => selection.TestClass == nameof(AcceptanceExecutedLaneCoverageTests));
        Assert.Equal("Mcg.AgentOrchestrator.Infrastructure.Tests", coverage.TestProject);
    }

    [Fact]
    public void ManifestOnlyChangeSelectsExecutedLaneCoveragePin()
    {
        const string manifestPath = "config/acceptance-manifest.json";
        const string coverageClass = nameof(AcceptanceExecutedLaneCoverageTests);
        var (selections, provenance) = PreTesterLiveTreeStructuralSelections.Select(
            VerifiedRepositoryRoot.Find(), [manifestPath], structuralPaths: null, progress: _ => { });

        Assert.Contains(selections, selection => selection.TestClass == coverageClass);
        Assert.Contains(provenance, entry => entry.Class == coverageClass &&
            entry.Kind == "live-tree-structural" && entry.Path == manifestPath);
    }

    [Fact]
    public void RepositoryReadersDeclareTheirGuardClassification()
    {
        var root = VerifiedRepositoryRoot.Find();
        var inventory = Inventory(root);
        var classified = ClassifiedNames(root);
        var violations = Unclassified(inventory, classified, Exemptions);
        var invalidExemptions = InvalidExemptions(inventory, classified, Exemptions);

        Assert.True(violations.Length == 0 && invalidExemptions.Length == 0,
            "Classify each repository-reading test with [LiveTreeStructural], the GuardTests suffix, " +
            "or an entry in PreTesterAlwaysRunGuardTestClasses.cs. Use Exemptions for a test with a specific reason " +
            "to stay out of guard selection." + Environment.NewLine +
            string.Join(Environment.NewLine, violations.Concat(invalidExemptions)));
    }

    [Theory]
    [InlineData("""() => { _ = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "AGENTS.md")); }""")]
    [InlineData("() => { ReadGuidance(); }")]
    [InlineData("() => ReadGuidance()")]
    public void SameFixtureIsReportedWithoutMarkerAndAcceptedWithMarker(string readCallback)
    {
        const string source = """
            public sealed partial class ExampleRepositoryReaderTests
            {
                [Fact]
                public void ChecksGuidance() => Assert.NotEmpty(ReadGuidance());
            }
            """;
        const string localSource = """
            public sealed class LocalRepositoryReaderTests
            {
                [Fact]
                public void ChecksGuidance()
                {
                    var root = VerifiedRepositoryRoot.Find();
                    Assert.NotEmpty(Read(root));

                    static string Read(string directory) => File.ReadAllText(Path.Combine(directory, "AGENTS.md"));
                }
            }
            """;
        var exceptionSource = $$"""
            public sealed class RepositoryReadExceptionTests
            {
                [Fact]
                public void GuidanceCanBeRead() => Assert.Null(Record.Exception({{readCallback}}));

                private static void ReadGuidance()
                {
                    _ = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "AGENTS.md"));
                }
            }
            """;
        const string helperSource = """
            public sealed partial class ExampleRepositoryReaderTests
            {
                private static string ReadGuidance() => SourceReader.Read(VerifiedRepositoryRoot.Find());
            }

            internal static class SourceReader
            {
                internal static string Read(string root) => File.ReadAllText(Path.Combine(root, "AGENTS.md"));
            }

            public sealed class TemporaryFileTests
            {
                [Fact]
                public void ReadsTemporaryFile()
                {
                    var root = VerifiedRepositoryRoot.Find();
                    Assert.NotEmpty(root);
                    _ = File.ReadAllText(Path.Combine(root, "AGENTS.md"));
                    var path = Path.Combine(Path.GetTempPath(), "example.txt");
                    Assert.NotEmpty(File.ReadAllText(path));
                    Assert.Null(Record.Exception(() => { _ = File.ReadAllText(path); }));
                    _ = Record.Exception(() => { _ = File.ReadAllText(Path.Combine(root, "AGENTS.md")); });
                    _ = Record.Exception(() => { ReadGuidance(root); });
                    ReadGuidance(root);
                    Assert.True(File.Exists(path), File.ReadAllText(Path.Combine(root, "AGENTS.md")));
                    // File.ReadAllText(Path.Combine(root, "AGENTS.md"));
                    var example = "File.ReadAllText(Path.Combine(root, \"AGENTS.md\"))";
                }

                private static void ReadGuidance(string root)
                {
                    _ = File.ReadAllText(Path.Combine(root, "AGENTS.md"));
                }
            }
            """;
        const string name = "ExampleRepositoryReaderTests";
        const string localName = "LocalRepositoryReaderTests";
        const string exceptionName = "RepositoryReadExceptionTests";
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "tests", "Fixture.Tests")).FullName;
            File.WriteAllText(Path.Combine(project, "Fixture.Tests.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(project, "ReaderHelpers.cs"), helperSource);
            var path = Path.Combine(project, name + ".cs");
            var localPath = Path.Combine(project, localName + ".cs");
            var exceptionPath = Path.Combine(project, exceptionName + ".cs");

            File.WriteAllText(path, source);
            File.WriteAllText(localPath, localSource);
            File.WriteAllText(exceptionPath, exceptionSource);
            var unmarked = Inventory(root);
            Assert.Collection(Unclassified(unmarked, ClassifiedNames(root), []),
                violation => Assert.StartsWith(name + " (", violation, StringComparison.Ordinal),
                violation => Assert.StartsWith(localName + " (", violation, StringComparison.Ordinal),
                violation => Assert.StartsWith(exceptionName + " (", violation, StringComparison.Ordinal));

            var marker = "[global::LiveTreeStructuralAttribute]" + Environment.NewLine;
            File.WriteAllText(path, marker + source);
            File.WriteAllText(localPath, marker + localSource);
            File.WriteAllText(exceptionPath, marker + exceptionSource);
            var marked = Inventory(root);
            Assert.Equal(new[] { name, localName, exceptionName }, marked.Where(test => test.IsGuard)
                .Select(test => test.Name).Order(StringComparer.Ordinal));
            Assert.Empty(Unclassified(marked, ClassifiedNames(root), []));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("MissingTests", "A reason", "MissingTests has no test class.")]
    [InlineData("ExampleTests", " ", "ExampleTests needs a one-line exemption reason.")]
    [InlineData("ExampleTests", "First\nSecond", "ExampleTests needs a one-line exemption reason.")]
    [InlineData("GuidanceTextBudgetTests", "A reason", "GuidanceTextBudgetTests must carry its marker.")]
    public void InvalidExemptionIsReported(string name, string reason, string expected)
    {
        TestClass[] tests = [new("ExampleTests", "ExampleTests.cs", IsGuard: true)];
        Assert.Contains(expected, InvalidExemptions(tests, new HashSet<string>(StringComparer.Ordinal),
            [new(name, reason)]));
    }

    private sealed record TestClass(string Name, string Path, bool IsGuard);

    private static HashSet<string> ClassifiedNames(string root) =>
        PreTesterLiveTreeStructuralSelections.DiscoverMarkedClasses(root)
            .Select(selection => selection.TestClass)
            .Concat(PreTesterAlwaysRunGuardTestClasses.Entries.Select(entry => entry.TestClass))
            .ToHashSet(StringComparer.Ordinal);

    private static bool IsClassified(string name, HashSet<string> classified) =>
        classified.Contains(name) || PreTesterTestSourceGuardClasses.ContainsClass(name);

    private static string[] Unclassified(
        TestClass[] inventory, HashSet<string> classified, Exemption[] exemptions)
    {
        var classes = inventory.ToLookup(test => test.Name, StringComparer.Ordinal);
        var exemptNames = exemptions.Select(entry => entry.TestClass)
            .Where(name => classes[name].Count() == 1).ToHashSet(StringComparer.Ordinal);
        return inventory.Where(test => test.IsGuard && !IsClassified(test.Name, classified) &&
                !exemptNames.Contains(test.Name))
            .Select(test => $"{test.Name} ({test.Path})").Order(StringComparer.Ordinal).ToArray();
    }

    private static string[] InvalidExemptions(
        TestClass[] inventory, HashSet<string> classified, Exemption[] exemptions)
    {
        var classes = inventory.ToLookup(test => test.Name, StringComparer.Ordinal);
        var failures = new List<string>();
        foreach (var (name, reason) in exemptions)
        {
            if (string.IsNullOrWhiteSpace(reason) || reason.Contains('\r') || reason.Contains('\n'))
                failures.Add($"{name} needs a one-line exemption reason.");
            if (RequiredGuards.Contains(name, StringComparer.Ordinal))
                failures.Add($"{name} must carry its marker.");
            if (!classes.Contains(name))
                failures.Add($"{name} has no test class.");
            else if (classes[name].Count() > 1)
                failures.Add($"{name} is ambiguous across test declarations.");
            else if (!classes[name].Any(test => test.IsGuard) || IsClassified(name, classified))
                failures.Add($"{name} no longer needs its exemption.");
        }

        return failures.ToArray();
    }

    private static TestClass[] Inventory(string root)
    {
        var tests = Path.Combine(root, "tests");
        var projectByDirectory = new Dictionary<string, string?>(StringComparer.Ordinal);
        var types = DeveloperDeferredTestSelections.EnumerateSourceFiles(tests)
            .SelectMany(path => ReadDeclarations(root, path, FindProject(Path.GetDirectoryName(path)!)))
            .GroupBy(entry => (entry.Project, Name: QualifiedTypeName(entry.Type)))
            .Select(group => new SourceClass(group.Key.Project, group.Select(entry => entry.Type).ToArray()))
            .ToLookup(type => type.Name, StringComparer.Ordinal);

        var analysis = new RepositoryReads(types);
        return types.SelectMany(group => group)
            .Where(type => type.Declarations.All(declaration =>
                !declaration.Modifiers.Any(SyntaxKind.AbstractKeyword) &&
                !declaration.Modifiers.Any(SyntaxKind.StaticKeyword)))
            .Select(type =>
            {
                var lineage = Lineage(type, types).ToArray();
                var methods = lineage.SelectMany(owner => owner.Members
                    .OfType<MethodDeclarationSyntax>().Where(IsTestMethod).Select(method => (owner, method)))
                    .ToArray();
                return (type, methods);
            })
            .Where(entry => entry.methods.Length != 0)
            .Select(entry => new TestClass(entry.type.Name, entry.type.Declarations[0].SyntaxTree.FilePath,
                entry.methods.Any(test => analysis.Inspect(test.owner, test.method, default).ChecksInvariant)))
            .ToArray();

        string? FindProject(string directory)
        {
            if (directory == tests) return null;
            if (projectByDirectory.TryGetValue(directory, out var known)) return known;
            return projectByDirectory[directory] =
                Directory.EnumerateFiles(directory, "*.csproj").Any()
                    ? directory
                    : FindProject(Path.GetDirectoryName(directory)!);
        }
    }

    private static IEnumerable<(string Project, ClassDeclarationSyntax Type)> ReadDeclarations(
        string root, string path, string? project)
    {
        if (project is null) yield break;
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (relative.Split('/').Any(part => part is "TestResults" or "playwright-report" or ".scratch") ||
            relative.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
            relative.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase))
            yield break;

        var syntax = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: relative);
        var error = syntax.GetDiagnostics().FirstOrDefault(item => item.Severity == DiagnosticSeverity.Error);
        if (error is not null)
            throw new InvalidDataException($"Cannot inspect test source '{relative}'. {error}");

        foreach (var declaration in syntax.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            yield return (project, declaration);
    }

    private sealed record SourceClass(string Project, ClassDeclarationSyntax[] Declarations)
    {
        internal string Name { get; } = Declarations[0].Identifier.ValueText;
        internal MemberDeclarationSyntax[] Members { get; } =
            Declarations.SelectMany(declaration => declaration.Members).ToArray();

        internal ILookup<string, MemberDeclarationSyntax> NamedMembers { get; } =
            Declarations.SelectMany(declaration => declaration.Members)
                .SelectMany(member => MemberNames(member).Select(name => (name, member)))
                .ToLookup(entry => entry.name, entry => entry.member, StringComparer.Ordinal);
    }

    private static IEnumerable<string> MemberNames(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => [method.Identifier.ValueText],
        PropertyDeclarationSyntax property => [property.Identifier.ValueText],
        FieldDeclarationSyntax field => field.Declaration.Variables.Select(variable => variable.Identifier.ValueText),
        _ => []
    };

    private static string QualifiedTypeName(ClassDeclarationSyntax type) =>
        string.Join(".", type.AncestorsAndSelf().Reverse().Select(node => node switch
        {
            BaseNamespaceDeclarationSyntax space => space.Name.ToString(),
            TypeDeclarationSyntax declaration => declaration.Identifier.ValueText + "`" + declaration.Arity,
            _ => null
        }).OfType<string>());

    private static SourceClass? ResolveType(
        SourceClass owner, string name, ILookup<string, SourceClass> types)
    {
        var candidates = types[name].ToArray();
        var local = candidates.Where(candidate => candidate.Project == owner.Project).ToArray();
        return local.Length == 1 ? local[0] : candidates.Length == 1 ? candidates[0] : null;
    }

    private static IEnumerable<SourceClass> Lineage(SourceClass type, ILookup<string, SourceClass> types)
    {
        var visited = new HashSet<SourceClass>();
        for (SourceClass? current = type; current is not null && visited.Add(current);)
        {
            yield return current;
            var parent = current.Declarations.Select(declaration => declaration.BaseList?.Types.FirstOrDefault())
                .OfType<BaseTypeSyntax>().FirstOrDefault();
            current = parent is null ? null : ResolveType(current, SimpleName(parent.Type), types);
        }
    }

    private static bool IsTestMethod(MethodDeclarationSyntax method) =>
        method.AttributeLists.SelectMany(list => list.Attributes)
            .Any(attribute => SimpleName(attribute.Name) is "Fact" or "FactAttribute" or "Theory" or "TheoryAttribute");

    // Follow both repository paths and evidence from reading them. An assertion can check
    // the data from a read or whether the read itself succeeded.
    private sealed class RepositoryReads(ILookup<string, SourceClass> types)
    {
        [Flags]
        internal enum Value { None = 0, RepositoryPath = 1, ReadResult = 2 }

        internal readonly record struct Arguments(ulong Paths, ulong Reads);
        internal readonly record struct Evidence(Value Result, bool ChecksInvariant, bool ReadsRepository);

        private readonly Dictionary<(MemberDeclarationSyntax Member, Arguments Arguments), Evidence> completed = new();
        private readonly HashSet<SyntaxNode> active = new();

        internal Evidence Inspect(SourceClass owner, MemberDeclarationSyntax member, Arguments arguments)
        {
            var key = (member, arguments);
            if (completed.TryGetValue(key, out var result)) return result;
            if (!active.Add(member)) return default;
            try
            {
                result = InspectBody(owner, member, arguments, new(StringComparer.Ordinal));
                completed.Add(key, result);
                return result;
            }
            finally
            {
                active.Remove(member);
            }
        }

        private Evidence InspectBody(
            SourceClass owner, SyntaxNode member, Arguments arguments, Dictionary<string, Value> values)
        {
            var readsRepository = false;
            var nodes = member.DescendantNodes(node => node == member || node is not LocalFunctionStatementSyntax).ToArray();
            var bindings = nodes.Select(node => node switch
            {
                VariableDeclaratorSyntax { Initializer: { } value } variable =>
                    (variable.Identifier.ValueText, value.Value),
                AssignmentExpressionSyntax { Left: IdentifierNameSyntax name } assignment =>
                    (name.Identifier.ValueText, assignment.Right),
                ForEachStatementSyntax loop => (loop.Identifier.ValueText, loop.Expression),
                IsPatternExpressionSyntax { Pattern: DeclarationPatternSyntax
                    { Designation: SingleVariableDesignationSyntax name } } pattern =>
                    (name.Identifier.ValueText, pattern.Expression),
                InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver } access,
                    ArgumentList.Arguments.Count: 1
                } call when access.Name.Identifier.ValueText is "Add" or "AddRange" =>
                    (receiver.Identifier.ValueText, call.ArgumentList.Arguments[0].Expression),
                _ => (string.Empty, (ExpressionSyntax?)null)
            }).Where(binding => binding.Item2 is not null).ToArray();

            foreach (var local in nodes.OfType<VariableDeclaratorSyntax>())
                values[local.Identifier.ValueText] = Value.None;
            var parameters = Parameters(member);
            for (var i = 0; i < parameters.Count; i++)
            {
                var bit = i < 64 ? 1ul << i : 0;
                values[parameters[i].Identifier.ValueText] =
                    ((arguments.Paths & bit) == 0 ? Value.None : Value.RepositoryPath) |
                    ((arguments.Reads & bit) == 0 ? Value.None : Value.ReadResult);
            }

            var checksInvariant = false;
            // Resolve local aliases and foreach paths even when a helper is declared later in the file.
            var localStatements = nodes.OfType<ExpressionStatementSyntax>()
                .Select(statement => statement.Expression).OfType<InvocationExpressionSyntax>()
                .Where(call => call.Expression is SimpleNameSyntax && FindLocalFunction(call, SimpleName(call.Expression)) is not null)
                .ToArray();
            var changed = false;
            do
            {
                changed = false;
                foreach (var (name, expression) in bindings)
                {
                    if (name == "_") continue;
                    MergeValue(name, GetValue(expression!) | ControlValue(expression!));
                }

                foreach (var call in localStatements)
                    InspectCall(call);
            } while (changed);

            foreach (var call in nodes.OfType<InvocationExpressionSyntax>())
                InspectCall(call);

            var result = member switch
            {
                MethodDeclarationSyntax { ExpressionBody: { } arrow } => GetValue(arrow.Expression),
                LocalFunctionStatementSyntax { ExpressionBody: { } arrow } => GetValue(arrow.Expression),
                PropertyDeclarationSyntax { ExpressionBody: { } arrow } => GetValue(arrow.Expression),
                PropertyDeclarationSyntax { Initializer: { } value } => GetValue(value.Value),
                FieldDeclarationSyntax field => Combine(field.Declaration.Variables
                    .Select(variable => GetValue(variable.Initializer?.Value))),
                _ => Combine(nodes.Select(node => node switch
                {
                    ReturnStatementSyntax statement when !statement.Ancestors().TakeWhile(node => node != member)
                        .Any(node => node is AnonymousFunctionExpressionSyntax) =>
                        GetValue(statement.Expression) | ControlValue(statement),
                    YieldStatementSyntax { Expression: { } expression } yield => GetValue(expression) | ControlValue(yield),
                    _ => Value.None
                }))
            };
            return new(result, checksInvariant, readsRepository);

            void TrackRead(SyntaxNode operation)
            {
                // Calls in deferred lambdas count when the enclosing call observes their execution.
                readsRepository |= !operation.Ancestors().TakeWhile(node => node != member)
                    .Any(node => node is AnonymousFunctionExpressionSyntax);
            }

            void MergeValue(string name, Value value)
            {
                var previous = values.GetValueOrDefault(name);
                values[name] = previous | value;
                changed |= (previous | value) != previous;
            }

            Value ControlValue(SyntaxNode node) => Combine(node.Ancestors().TakeWhile(ancestor => ancestor != member)
                .Select(ancestor => ancestor switch
                {
                    IfStatementSyntax conditional when !conditional.Condition.Span.Contains(node.Span) =>
                        GetValue(conditional.Condition),
                    ForEachStatementSyntax loop when loop.Statement.Span.Contains(node.Span) => GetValue(loop.Expression),
                    _ => Value.None
                })) & Value.ReadResult;

            Value GetValue(ExpressionSyntax? expression) => expression switch
            {
                null => Value.None,
                InvocationExpressionSyntax call => InspectCall(call),
                SimpleNameSyntax name => values.TryGetValue(name.Identifier.ValueText, out var value)
                    ? value : ReferencedValue(name),
                MemberAccessExpressionSyntax access => ReferencedValue(access) | GetValue(access.Expression),
                AnonymousFunctionExpressionSyntax { Block: { } block } => Combine(block
                    .DescendantNodes(node => node is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
                    .OfType<ReturnStatementSyntax>().Select(statement => GetValue(statement.Expression))),
                InterpolatedStringExpressionSyntax text => Combine(text.Contents.OfType<InterpolationSyntax>()
                    .Select(part => GetValue(part.Expression))),
                _ => Combine(expression.ChildNodes().OfType<ExpressionSyntax>().Select(GetValue))
            };

            Value ReferencedValue(ExpressionSyntax expression)
            {
                var result = Value.None;
                foreach (var (type, target) in Targets(owner, expression))
                {
                    if (target is not (FieldDeclarationSyntax or PropertyDeclarationSyntax)) continue;
                    var evidence = Inspect(type, target, default);
                    checksInvariant |= evidence.ChecksInvariant;
                    if (evidence.ReadsRepository) TrackRead(expression);
                    result |= evidence.Result;
                }
                return result;
            }

            Value InspectCall(InvocationExpressionSyntax call, bool observeReadEffect = false)
            {
                var name = SimpleName(call.Expression);
                var receiver = (call.Expression as MemberAccessExpressionSyntax)?.Expression;
                var typeName = receiver is null ? "" : SimpleName(receiver);
                if (name is "FindRepositoryRoot" or "FindRepositoryRootFromSource" ||
                    (typeName, name) is ("VerifiedRepositoryRoot", "Find")) return Value.RepositoryPath;

                var args = call.ArgumentList.Arguments;
                if ((typeName, name) is ("Record", "Exception" or "ExceptionAsync") &&
                    args.FirstOrDefault()?.Expression is AnonymousFunctionExpressionSyntax callback)
                {
                    // The recorded exception depends on the action even if it discards the read result.
                    var observed = Combine(callback.Body.DescendantNodesAndSelf(node =>
                            node is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
                        .OfType<InvocationExpressionSyntax>()
                        .Select(invocation => InspectCall(invocation, observeReadEffect: true))) & Value.ReadResult;
                    return WithReadEffect(observed, HasRead(observed));
                }

                var inputs = args.Select(argument => GetValue(argument.Expression)).ToArray();
                var receiverValue = GetValue(receiver);
                if (typeName == "Assert")
                {
                    var assertedValue = name switch
                    {
                        "Fail" => Value.None,
                        "True" or "False" => Combine(args.Select((argument, index) =>
                            argument.NameColon?.Name.Identifier.ValueText == "condition" ||
                            index == 0 && argument.NameColon is null ? inputs[index] : Value.None)),
                        _ => Combine(inputs)
                    };
                    checksInvariant |= HasRead(assertedValue | ControlValue(call));
                    return assertedValue;
                }

                if (IsFileRead(typeName, name) && HasPath(inputs.FirstOrDefault()) ||
                    HasPath(receiverValue) && name is "EnumerateFiles" or "GetText" or "GetLines" or "GetSyntaxTree")
                {
                    var read = typeName is "Directory" || name is "EnumerateFiles" or "EnumerateSourceFiles" or "Get"
                        ? Value.RepositoryPath | Value.ReadResult : Value.ReadResult;
                    return WithReadEffect(read, true);
                }

                if (call.Expression is SimpleNameSyntax && FindLocalFunction(call, name) is { } local)
                {
                    if (!active.Add(local)) return Value.None;
                    try
                    {
                        var captured = new Dictionary<string, Value>(values, StringComparer.Ordinal);
                        var evidence = InspectBody(owner, local, BindArguments(args, inputs, Parameters(local)), captured);
                        // A closure can update a collection declared by its caller before that collection is asserted.
                        var localNames = Parameters(local).Select(parameter => parameter.Identifier.ValueText)
                            .Concat(local.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                                .Select(variable => variable.Identifier.ValueText)).ToHashSet(StringComparer.Ordinal);
                        foreach (var capturedName in values.Keys.Where(name => !localNames.Contains(name)).ToArray())
                            MergeValue(capturedName, captured[capturedName]);
                        checksInvariant |= evidence.ChecksInvariant;
                        return WithReadEffect(evidence.Result, evidence.ReadsRepository);
                    }
                    finally
                    {
                        active.Remove(local);
                    }
                }

                var foundTarget = false;
                var targetReadsRepository = false;
                var result = Value.None;
                foreach (var (type, target) in Targets(owner, call.Expression))
                {
                    if (target is not MethodDeclarationSyntax method) continue;
                    var formal = Parameters(method);
                    if (args.Count > formal.Count || formal.Skip(args.Count).Any(p => p.Default is null)) continue;
                    foundTarget = true;
                    var evidence = Inspect(type, target, BindArguments(args, inputs, formal));
                    checksInvariant |= evidence.ChecksInvariant;
                    targetReadsRepository |= evidence.ReadsRepository;
                    result |= evidence.Result;
                }

                if (foundTarget) return WithReadEffect(result, targetReadsRepository);
                if (typeName == "Path" && name is "Combine" or "Join" or "GetFullPath" or "GetDirectoryName" or "GetRelativePath")
                    return Combine(inputs);
                return receiverValue | (Combine(inputs) & Value.ReadResult);

                Value WithReadEffect(Value result, bool performsRead)
                {
                    if (!performsRead) return result;
                    TrackRead(call);
                    return observeReadEffect ? result | Value.ReadResult : result;
                }
            }
        }

        private static Value Combine(IEnumerable<Value> values) => values.Aggregate(Value.None, (left, right) => left | right);

        private static bool HasPath(Value value) => (value & Value.RepositoryPath) != 0;

        private static bool HasRead(Value value) => (value & Value.ReadResult) != 0;

        private static LocalFunctionStatementSyntax? FindLocalFunction(InvocationExpressionSyntax call, string name) =>
            call.Ancestors().OfType<BlockSyntax>().SelectMany(block => block.Statements.OfType<LocalFunctionStatementSyntax>())
                .FirstOrDefault(local => local.Identifier.ValueText == name);

        private static Arguments BindArguments(SeparatedSyntaxList<ArgumentSyntax> arguments,
            Value[] inputs, SeparatedSyntaxList<ParameterSyntax> parameters)
        {
            ulong paths = 0;
            ulong reads = 0;
            for (var i = 0; i < arguments.Count; i++)
            {
                var index = arguments[i].NameColon is { } named
                    ? parameters.IndexOf(parameter => parameter.Identifier.ValueText == named.Name.Identifier.ValueText)
                    : i;
                if (index < 0 || index >= parameters.Count || index >= 64) continue;
                if (HasPath(inputs[i])) paths |= 1ul << index;
                if (HasRead(inputs[i])) reads |= 1ul << index;
            }

            return new(paths, reads);
        }

        private IEnumerable<(SourceClass Owner, MemberDeclarationSyntax Member)> Targets(
            SourceClass owner, ExpressionSyntax expression)
        {
            var target = expression switch
            {
                SimpleNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } => owner,
                MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } =>
                    Lineage(owner, types).Skip(1).FirstOrDefault(),
                MemberAccessExpressionSyntax access => ResolveType(owner, SimpleName(access.Expression), types),
                _ => null
            };
            if (target is null) yield break;

            var name = SimpleName(expression);
            foreach (var type in Lineage(target, types))
            foreach (var member in type.NamedMembers[name])
                yield return (type, member);
        }

        private static SeparatedSyntaxList<ParameterSyntax> Parameters(SyntaxNode member) => member switch
        {
            MethodDeclarationSyntax method => method.ParameterList.Parameters,
            LocalFunctionStatementSyntax local => local.ParameterList.Parameters,
            _ => default
        };

        private static bool IsFileRead(string type, string name) => (type, name) is
            ("File", "ReadAllText" or "ReadAllTextAsync" or "ReadAllLines" or "ReadAllLinesAsync" or "ReadLines" or
                "ReadAllBytes" or "ReadAllBytesAsync" or "OpenRead" or "OpenText") or
            ("Directory", "EnumerateFiles" or "GetFiles" or "EnumerateDirectories" or "GetDirectories" or
                "EnumerateFileSystemEntries" or "GetFileSystemEntries") or ("XDocument", "Load" or "LoadAsync") or
            ("DeveloperDeferredTestSelections", "EnumerateSourceFiles") or
            ("PreTesterLiveTreeStructuralSelections", "DiscoverMarkedClasses") or
            ("RepositorySourceSnapshotCache", "Get");
    }

    private static string SimpleName(SyntaxNode syntax) => syntax switch
    {
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        _ => ""
    };
}
