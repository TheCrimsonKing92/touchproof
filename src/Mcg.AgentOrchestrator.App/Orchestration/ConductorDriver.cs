using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.SubscriptionPlanning;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record WorkerAdmissionSnapshot(
    int ConfiguredWorkerCap,
    int AdmissionCapacity,
    int ReservedGateSlots,
    int EffectiveWorkerCap);

internal sealed partial class ConductorDriver
{
    internal static DispatchReadinessVerdict EvaluateConductorReadiness(
        AgentOrchestratorKernel kernel, Goal goal, IReadOnlyList<AgentDefinition> agents,
        WorkerProfileCatalog profiles, DateTimeOffset now, ModelInventory? inventory = null, string? executionDirectory = null, Func<string, GoalId, string?>? resolveWorktree = null, string? integrationBranch = null) =>
        GoalExecutionProjection.Build(goal, agents, executionDirectory, profiles, kernel.ProviderHoldScope, now, resolveWorktree, kernel, inventory, integrationBranch).Verdict;
    private sealed record JournalLifecycleFacts(bool IsMerged, bool IsRecorded, bool IsCleanedUp);
    internal sealed class EvidenceMutationLeaseUnavailableException(string message)
        : InvalidOperationException(message);
    private const int MaxCriterionRetryEvidenceLines = 30;
    internal static readonly TimeSpan EvidenceMutationLeaseDuration = TimeSpan.FromMinutes(30);
    private const string CleanBaselineRedCorrelationKeyPrefix = "clean-baseline-red:";

    private const string FindingEvidenceRetryMessagePrefix = TaskRetryCauseReceiptLegacyReader.FindingEvidenceOnDemandPrefix;
    private const int MaxReviewFindingContractRepairsPerRound = 2;
    private const string ReviewContractRepairRetryMessagePrefix = TaskRetryCauseReceiptLegacyReader.ReviewFindingContractRepairPrefix;
    private static readonly string[] MechanicalReviewerRetryMessagePrefixes =
        [FindingEvidenceRetryMessagePrefix, ReviewContractRepairRetryMessagePrefix];
    private readonly Func<Goal, GoalLifecycleFacts> _getFacts;
    private readonly Func<int> _getRunningPaidWorkerCount;
    private readonly Func<Goal, string> _createWorkspace;
    private Func<Goal, DeveloperBranchIntegrationResult> _integrateMainBeforeDeveloperDispatch;
    private readonly Func<Goal, AgentRole, DeveloperBranchIntegrationResult>? _integrateMainBeforeReadOnlyDispatch;
    private readonly Action<Goal, DeveloperBranchIntegrationResult> _recordPreDispatchIntegrationReceipt;
    private readonly Func<Goal, ConductorAutonomyPolicy, DispatchStartOutcome> _dispatchAndStart;
    private readonly Func<Goal, ConductorAutonomyPolicy, DispatchStartOutcome> _startRecordedDispatches;
    private readonly Func<Goal, GoalEvidenceOperationScope?>? _prepareMissingWorkspace;
    private readonly Func<Goal, ConductorAutonomyPolicy, GoalEvidenceOperationScope?, DispatchStartOutcome>? _dispatchWithWorkspaceOwnership;
    private readonly Func<Goal, ConductorAutonomyPolicy, GoalEvidenceOperationScope?, DispatchStartOutcome>? _startWithWorkspaceOwnership;
    private readonly Func<Goal, TaskId, bool> _reconcileExitedDispatch;
    private readonly Action<Goal, FailedGoalRecoveryDecision>? _beforeFailedGoalRecoveryEffect;
    private readonly Func<string> _buildServerShutdown;
    private readonly Func<Goal, int?, DotnetBuildEnvironmentLease?, CancellationToken, AcceptanceRunExecutionOptions, AcceptanceVerificationSummary> _runAcceptanceVerification;
    private readonly Action<Goal, AcceptanceVerificationSummary> _runAdvisorySemanticAcceptance;
    private readonly Func<Goal, string, DotnetBuildEnvironmentLease?, CancellationToken, FocusedEvidenceRunResult> _runFocusedEvidence;
    private readonly Func<Goal, string, DotnetBuildEnvironmentLease?, CancellationToken, FocusedEvidenceRunResult> _runDualArmFocusedEvidence;
    internal readonly bool _focusedEvidenceRunnerConfigured;
    internal readonly Func<Goal, PreReviewEvidenceContext> _getPreReviewEvidenceContext;
    private readonly Func<Goal, string?> _getPreReviewCandidateSha;
    internal readonly Func<Goal, AcceptanceGateEngineSettings> _getFindingEvidenceEngineSettings;
    internal readonly Func<Goal, string, string, IReadOnlyList<string>> _resolveFindingEvidenceSiblingClasses;
    private readonly Action<GoalId, TaskId, PreReviewEvidenceReceipt> _recordPreReviewEvidence;
    private readonly Action<GoalId, TaskId, string, int> _recordPreReviewMappingEscalationSuppressed;
    internal readonly Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, TaskSpec> _retryTask;
    private readonly Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, TaskRetryCauseReceipt, TaskSpec>? _retryTaskWithCauseReceipt;
    internal Func<GoalId, string, TaskSpec> AddPreReviewTester { get; set; } = PreReviewTesterInsertion.Unconfigured;
    private readonly Action<GoalId, TaskId, string> _recordTaskNote;
    private readonly AgentOrchestratorKernel? _findingStagnationKernel;
    internal readonly Action<GoalId, TaskId, string> _recordFindingEvidenceRequest;
    internal readonly Action<GoalId, TaskId, string> _recordFindingEvidenceRun;
    internal readonly Action<GoalId, TaskId, string> _checkpointFindingEvidenceRun;
    private readonly Action<GoalId, TaskId, string, IReadOnlyList<string>, string, AgentRole, string, string> _recordFindingEvidenceSuppressed;
    internal readonly Action<GoalId, TaskId, string, FindingEvidenceOutcome, FindingEvidenceReceipt?> _recordFindingEvidenceOutcome;
    internal readonly Action<GoalId, TaskId, IReadOnlyList<FindingEvidenceRequestDisposition>> _recordFindingEvidenceRequestDispositions;
    private readonly Func<GoalId, TaskId, IReadOnlyList<string>, int> _recordCriterionRetryFeedback;
    private readonly Action<GoalId, TaskId> _clearCriterionRetryFeedback;
    private readonly Action<
        Goal,
        IReadOnlyList<string>,
        string?,
        string?,
        IReadOnlyList<AcceptanceCheckAttribution>?,
        string?> _recordAcceptanceFailure;
    private readonly Action<Goal> _clearAcceptanceFailure;
    private readonly Func<Goal, GoalWorktreeRebaseResult> _rebaseOntoMain;
    private readonly Func<Goal, LandingEscalationRecheckResult> _recheckPreLandingRebaseConflict;
    private readonly Func<Goal, ConductorAutonomyPolicy, LandingResult> _land;
    private readonly Action<Goal, LandingResult> _afterSuccessfulLanding;
    private readonly Action<Goal> _record;
    private readonly Func<Goal, GoalWorktreeRemoveResult> _cleanup;
    private readonly Action<Goal> _completeGoal;
    private readonly Func<Goal, GoalLifecycleState, string, string?, LandingEscalationWriteResult> _writeEscalation;
    private readonly Action<Goal, GoalLifecycleState> _resolveParkedWaitEscalations;
    internal readonly Func<Goal, ChangeRiskTier?> _classifyChangeRisk;
    private readonly ChangeRiskClassificationMemo _changeRiskMemo = new();
    private readonly Action<TimeSpan> _emptyOutputBackoffDelay;
    private readonly Func<Goal, DispatchReadinessVerdict> _evaluateReadiness;
    private readonly Func<Goal, string, bool> _normalizeLifecycleState;
    private readonly PlannerEvidenceReadiness _plannerEvidenceReadiness;
    private readonly Func<WorkerSandboxPrepRecoverableAction, bool> _recoverSandboxPrep;
    private readonly Action<Goal, string> _recordMissingBranchRetirement;
    internal readonly Func<Goal, IReadOnlyList<string>> _getLandingFileScopes;
    private readonly Func<Goal, Func<IReadOnlyList<string>>> _prepareRecoveryFailureSourceChangedPaths;
    private readonly Func<Goal, bool> _isVerificationGateSatisfied;
    private readonly GateReadyCandidateProjector? _gateReadyCandidateProjector;
    internal readonly AgentOrchestratorKernel? _cohortKernel;
    internal readonly OrchestratorWorkspace? _cohortWorkspace;
    private readonly GoalWorktreeCleanupHooks _cohortCleanupHooks = new();
    internal readonly IGoalAcceptanceVerifier? _cohortAcceptanceVerifier;
    private readonly IGoalLifecycleEventWriter? _cohortEventWriter;
    private readonly CohortAcceptanceStore? _cohortAcceptanceStore;
    private readonly MergeTrainAcceptanceStore? _mergeTrainAcceptanceStore;
    private readonly ConcurrentDictionary<string, CohortGateRun> _cohortGateRuns = new(StringComparer.Ordinal);
    private Action<Action> _startCohortGateBackground;
    private readonly Func<
        ConductorMergeTrainSelection,
        IReadOnlyList<Goal>,
        ConductorAutonomyPolicy,
        ConductorMergeTrainRunResult>? _runMergeTrainOverride;
    private readonly Func<Goal, int> _getAcceptanceSlotCount;
    private readonly Func<int> _getWorkerAdmissionCapacity;
    private readonly Func<bool> _hasGateReadyGoal;
    private readonly Func<Goal, string?> _tryBuildAwaitingClarificationEscalationReason;
    private readonly Func<Goal, string, IDisposable?> _tryAcquireEvidenceMutationLease;
    private readonly Func<Goal, GoalEvidenceOperationStart>? _tryBeginDeveloperIntegrationEvidenceOperation;
    private readonly Func<Goal, GoalEvidenceLeaseFact?>? _tryRecoverTerminalDeveloperIntegrationLease;
    private readonly Func<Goal, ReconcileAcceptanceLeaseState?> _getEvidenceMutationLease;
    private readonly Func<Goal, (string? BranchHeadSha, string? MainHeadSha)> _resolveAcceptanceHeads;
    internal readonly Func<DateTimeOffset> _utcNow;
    internal readonly string? _executionDirectory;
    private readonly string _integrationBranch;
    private readonly ConductorParallelAcceptanceAttemptCoordinator _parallelAcceptanceAttemptCoordinator;
    internal PassedGateHoldAttention? PassedGateHoldAttention { get; set; }
    internal PullRequestDeliveryTracker? PullRequestDeliveryTracker { get; set; }
    internal AwaitingVerificationGateAttention? AwaitingVerificationGateAttention { get; set; }
    internal StalledEvidenceWaitAttention? StalledEvidenceWaitAttention { get; set; }
    internal PlannerBriefAmendmentHoldStalledAttention? PlannerBriefAmendmentHoldStalledAttention { get; set; }
    internal Func<IEnumerable<Goal>, IReadOnlyList<string>>? RefreshHeldGateReceipts { get; set; }
    internal readonly ConductorParallelAcceptanceAttemptCoordinator _focusedEvidenceAttemptCoordinator;
    private readonly bool _parallelAcceptanceEnabled;
    private readonly List<(ConductorLandingReceipt Receipt, string TrainId, string ReceiptId)>
        _pendingRecoveredMergeTrainLandingReceipts = [];
    private bool _mergeTrainCensusRecoveryPending;
    private Action<ConductorLandingReceipt>? _successfulLandingSink;
    internal bool _buildServerShutdownRanThisTick;
    private bool _isConductorTick;
    private Func<Goal, bool>? _isFallbackAcceptanceWaiterEligible;
    private readonly SoloRepairTickRevisionMemo _soloRepairTickRevisions = new();
    internal AgentOrchestratorKernel? _conductorTickKernel;
    internal int _conductorTick;

    internal Action<string>? PhaseTimingSink { get; set; }
    internal Action<ConductorLandingReceipt>? SuccessfulLandingSink
    {
        get => _successfulLandingSink;
        set
        {
            _successfulLandingSink = value;
            MergeTrainLandingRecovery.Flush(_pendingRecoveredMergeTrainLandingReceipts, _mergeTrainAcceptanceStore, value);
        }
    }
    internal Action<GoalId>? DispatchRecordWriteSucceededSink { get; set; }
    internal Func<string?>? LandingMutationBlocker { get; set; }
    internal SliceBatchAdmissionEvaluator? SliceBatchAdmissionEvaluator { get; set; }
    internal SliceBatchParentExecutionGuard? SliceBatchParentExecutionGuard { get; set; }

    internal WorkerAdmissionSnapshot GetWorkerAdmissionSnapshot(ConductorAutonomyPolicy policy)
    {
        var admissionCapacity = Math.Max(0, _getWorkerAdmissionCapacity());
        var reservedGateSlots = _hasGateReadyGoal() ? 1 : 0;
        var effectiveWorkerCap = Math.Min(
            policy.MaxConcurrentPaidWorkers,
            Math.Max(0, admissionCapacity - reservedGateSlots));
        return new WorkerAdmissionSnapshot(
            policy.MaxConcurrentPaidWorkers,
            admissionCapacity,
            reservedGateSlots,
            effectiveWorkerCap);
    }

    public ConductorDriver(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        IGoalAcceptanceVerifier acceptanceVerifier,
        IReadOnlyList<AgentDefinition> agents,
        WorkerProfileCatalog profiles,
        IModelProviderRegistry? providers = null,
        Action<AgentOrchestratorKernel, IReadOnlyCollection<GoalId>>? persistCriticalDispatchStart = null,
        Func<GoalId, TaskId, InterruptedDispatchStateRead>? readCurrentInterruptedDispatchState = null,
        bool runAcceptanceAttemptsInCurrentProcess = false,
        Action<GoalSnapshot>? recordDurableGoalBaseline = null,
        GoalWorktreeCleanupHooks? cleanupHooks = null, Func<DateTimeOffset>? utcNow = null,
        ConductorParallelAcceptanceAttemptCoordinator? parallelAcceptanceAttemptCoordinator = null,
        ISoloBaselineRepairIntake? repairIntake = null,
        ProviderConnectionStatusAdapters? providerStatusAdapters = null)
    {
        var dir = workspace.ExecutionDirectory;
        _executionDirectory = dir;
        _readAcceptanceEngineHealth = () => PostLandingCanaryFactory.CreateCircuit(workspace).Read();
        _integrationBranch = workspace.IntegrationBranch;
        _resolveAcceptanceHeads = goal => (TryResolveAcceptanceBranchHead(goal), TryResolveGitHead(dir));
        _getAcceptanceSlotCount = _ => ConductorBatchLoop.DefaultParallelAcceptanceCapacity;
        _getWorkerAdmissionCapacity = () => ConductorBatchLoop.WorkerAdmissionCapacity;
        _parallelAcceptanceEnabled = true;
        _cohortCleanupHooks = cleanupHooks ?? new GoalWorktreeCleanupHooks();
        _workerBuildArtifactsPath = goalId => DotnetBuildEnvironmentManager.GoalArtifactsPath(goalId, _cohortCleanupHooks.BuildStorageRoot);
        _parallelAcceptanceAttemptCoordinator = parallelAcceptanceAttemptCoordinator ?? OwnedChildAttemptCoordinatorFactory.CreateGate(
            workspace, _cohortCleanupHooks.BuildStorageRoot,
            RunParallelLandingAcceptancePreSlot, runAcceptanceAttemptsInCurrentProcess);
        _apparatusRedGate = ApparatusRedGate.ForWorkspace(workspace);
        (_acceptanceEventSink, _noTickAcceptancePollDelay, _noTickAcceptancePollTimeout) = CreateProductionAcceptanceWaitConfiguration(workspace);
        _focusedEvidenceAttemptCoordinator = OwnedChildAttemptCoordinatorFactory.CreateFocusedEvidence(
            workspace, _cohortCleanupHooks.BuildStorageRoot);
        var eventWriter = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory, integrationBranch: workspace.IntegrationBranch, committed: GoalLifecycleChangeSink.Create(workspace));
        _cohortKernel = kernel;
        ConfigureCandidateIdentity(kernel, workspace, runAcceptanceAttemptsInCurrentProcess);
        _cohortWorkspace = workspace;
        (PreTesterPlanningAttempts, PreReviewPlanningAttempts) = OwnedChildAttemptCoordinatorFactory.CreateTestImpactPlanning(workspace, runAcceptanceAttemptsInCurrentProcess);
        _soloBaselineRepair = new(workspace, kernel, acceptanceVerifier, _soloRepairTickRevisions.WrapReader(ReadCurrentCohortAttributionRevisions),
            ReadSoloAcceptanceContext, () => SoloAcceptanceFailure, GetFacts, WriteEscalation,
            (key, token) => CohortPartitionStableSlotLeaseSource?.Invoke(key, token) ?? _parallelAcceptanceAttemptCoordinator.AcquireCohortStableSlotLease(key, token),
            PrepareSoloRepairAttribution, repairIntake, runAcceptanceAttemptsInCurrentProcess ? null : OwnedChildAttemptCoordinatorFactory.CreateSoloRepairCheck(workspace, _cohortCleanupHooks.BuildStorageRoot));
        _runDeveloperCompletionStructuralPreflight = path =>
            DeveloperCompletionStructuralPreflight.Evaluate(path, workspace.ProjectHomeDirectoryOrNull, workspace.IntegrationBranch);
        _cohortAcceptanceVerifier = acceptanceVerifier;
        _cohortEventWriter = eventWriter;
        var dispatchRunner = OperatorCancelAwareDispatchRunner.ForWorkspace(workspace);
        _reconcileExitedDispatch = (goal, taskId) =>
            ExitedDispatchReconciliationExecutor.ReconcileTask(kernel, goal.Id, taskId, dispatchRunner);
        _cohortAcceptanceStore = new CohortAcceptanceStore(
            Path.Combine(workspace.OrchestratorDirectory, "cohort-acceptance.db"));
        _startCohortGateBackground = action =>
        {
            _ = Task.Run(action);
        };
        _mergeTrainAcceptanceStore = new MergeTrainAcceptanceStore(
            Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
        var dispatchLifecycleGate = new CriticalDispatchLifecycleEventGate(eventWriter);
        kernel.SetEventWriter(dispatchLifecycleGate);
        void RecordDurableGoalBaseline(GoalSnapshot snapshot)
        {
            kernel.ReleaseDispatchStartRecovery(new GoalId(snapshot.Id));
            recordDurableGoalBaseline?.Invoke(snapshot);
        }
        _tryBuildAwaitingClarificationEscalationReason = goal =>
            GoalRefinementGate.TryBuildAwaitingClarificationEscalationReason(workspace, goal, eventWriter, out var reason)
                ? reason
                : null;
        var journalFacts = new ConcurrentDictionary<GoalId, JournalLifecycleFacts>();
        var worktreeSnapshot = GoalWorktrees.ResolveAll(dir, kernel.Goals.Select(goal => goal.Id).ToArray())
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        static JournalLifecycleFacts ProjectJournalFacts(GoalOperationJournalSummary journal) => new(
            GoalOperationJournal.HasCompletedLandingEvidence(journal),
            GoalOperationJournal.HasCompletedRecordEvidence(journal),
            GoalOperationJournal.HasCompletedCleanupEvidence(journal));
        JournalLifecycleFacts ReadInitialJournalFacts(GoalId goalId) =>
            ProjectJournalFacts(GoalOperationJournal.ReadActive(dir, goalId));
        void RefreshJournal(GoalId goalId) =>
            journalFacts[goalId] = ProjectJournalFacts(GoalOperationJournal.Read(dir, goalId));
        var workspacePreparation = new ConductorWorkspacePreparation(
            workspace, EvidenceMutationLeaseDuration, () => kernel.Goals.ToArray(), _cohortCleanupHooks,
            (goal, path) =>
            {
                worktreeSnapshot[goal.Id] = path;
                RefreshJournal(goal.Id);
            });
        _tryBeginDeveloperIntegrationEvidenceOperation = workspacePreparation.BeginDeveloperIntegration;
        _tryRecoverTerminalDeveloperIntegrationLease = workspacePreparation.Coordinator.TryRecoverTerminal;
        _getEvidenceMutationLease = workspacePreparation.ReadLease;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _tryAcquireEvidenceMutationLease = workspacePreparation.AcquireMutationLease;
        _prepareMissingWorkspace = workspacePreparation.PrepareMissing;
        void RecordMissingBranchRetirement(Goal goal, string detail)
        {
            GoalOperationJournal.RecordTerminalDisposition(
                dir,
                goal,
                new GoalTerminalDisposition(GoalTerminalDispositionKind.Retired, detail));
            kernel.CompleteGoal(goal.Id, detail);
            RefreshJournal(goal.Id);
        }

        _getFacts = goal =>
        {
            if (goal.Status is GoalStatus.Verifying or GoalStatus.Verified or GoalStatus.Completed)
            {
                RefreshJournal(goal.Id);
            }

            var workspaceExists = worktreeSnapshot.ContainsKey(goal.Id);
            // Initial facts deliberately match ReadAll's active-journal-only population policy.
            // Refreshes remain archive-aware, preserving the existing behavior for completed goals.
            var persistedFacts = journalFacts.GetOrAdd(goal.Id, ReadInitialJournalFacts);
            var hasOpenClarification = GoalRefinementGate.HasOpenClarificationAfterPriorBriefSupersession(workspace, goal);
            return new GoalLifecycleFacts(
                workspaceExists,
                IsBlocked: false,
                persistedFacts.IsMerged,
                persistedFacts.IsRecorded,
                persistedFacts.IsCleanedUp,
                hasOpenClarification);
        };

        _getRunningPaidWorkerCount = () =>
            kernel.Goals.Sum(g => g.Tasks.Count(t => t.LastProcess is { IsRunning: true }));
        _hasGateReadyGoal = () =>
            kernel.Goals.Any(g =>
            {
                var state = GoalLifecycle.ResolveState(g, _getFacts(g));
                return state is GoalLifecycleState.Verifying or GoalLifecycleState.Verified;
            });

        _createWorkspace = workspacePreparation.Create;
        DispatchStartOutcome DispatchAndStart(Goal goal, ConductorAutonomyPolicy policy, GoalEvidenceOperationScope? workspaceOwnership)
        {
            using var evidenceMutationLease = workspaceOwnership is null
                ? ConductorTickStepLedger.MeasureWalkSubstep("dispatch-start-evidence-lease", () => _tryAcquireEvidenceMutationLease(goal, "conductor:dispatch")) : null;
            if (evidenceMutationLease is null && workspaceOwnership is null)
            {
                return DispatchStartOutcome.Deferred(
                    $"Goal evidence mutation is blocked by concurrent acceptance or replacement for {goal.Id.Value}.");
            }
            using var dispatchStart = ConductorTickStepLedger.MeasureWalkSubstep("dispatch-start-journal-begin", () =>
            {
                GoalOperationJournal.Begin(dir, goal, "conductor:dispatch", "Starting subscription dispatch.");
                return kernel.BeginDispatchStart(goal.Id);
            });
            var goalSnapshotBeforeDispatch = kernel.GetSnapshotBeforeDispatchStart(goal.Id)!;
            SubscriptionStartResult result;
            using var dispatchCheckpoint = CriticalDispatchLifecycleCheckpoint.Begin(
                dispatchLifecycleGate, kernel, goal.Id, persistCriticalDispatchStart,
                goalId => DispatchRecordWriteSucceededSink?.Invoke(goalId));
            try
            {
                using var readyTiming = ConductorTickStepLedger.OpenWalkSubstep("dispatch-start-subscription-ready");
                result = new GoalDispatchOperations().StartSubscriptionReadyTasks(
                    kernel, workspace, goal, agents, profiles, providers ?? new InMemoryModelProviderRegistry([]),
                    approveHighRiskOwnership: policy.AllowsAutonomousHighRiskOwnership,
                    checkpointBeforeWorkerStart: FindingEvidenceContinuationCoordinator.FindingEvidenceDispatchCheckpoint(this, dispatchCheckpoint),
                    readCurrentInterruptedDispatchState: readCurrentInterruptedDispatchState,
                    conductorPolicy: policy, recordDurableGoalBaseline: RecordDurableGoalBaseline,
                    excludedTaskIds: GetUnchangedCandidateExclusions(goal), admitProviderBudgetProbe: true, utcNow: _utcNow,
                    providerAvailability: ProviderAvailabilityResolver.ForWorkspace(workspace, profiles, _utcNow, providerStatusAdapters));
            }
            catch (DispatchRecordWriteException ex)
            {
                if (ex.PreservesAuthoritativeState)
                {
                    var reason = ex.InnerException?.Message ?? ex.Message;
                    GoalOperationJournal.Failed(dir, goal, "conductor:dispatch", reason);
                    return DispatchStartOutcome.Deferred(reason);
                }

                if (!ex.ProcessMayHaveStarted && dispatchCheckpoint?.HasCommitted != true)
                    kernel.ReplaceGoalWithSnapshot(goalSnapshotBeforeDispatch);
                throw;
            }
            catch (Exception ex) when (ex is not ProviderCliTestHostLaunchException)
            {
                var mapped = DispatchStartOutcome.FromDispatchException(
                    ex,
                    "Subscription dispatch start failed");
                if (mapped.Category == DispatchStartOutcomeCategory.Deferred)
                    return mapped;

                GoalOperationJournal.Failed(dir, goal, "conductor:dispatch", mapped.Reason!);
                return mapped;
            }
            var outcome = ClassifySubscriptionStartForConductor(result);
            if (outcome.Category == DispatchStartOutcomeCategory.RecoverableSandboxPrep)
            {
                GoalOperationJournal.Failed(dir, goal, "conductor:dispatch",
                    $"Recoverable Low-IL sandbox prep action required: {outcome.Reason}");
                return outcome;
            }
            if (outcome.Category == DispatchStartOutcomeCategory.Started)
                GoalOperationJournal.Completed(dir, goal, "conductor:dispatch",
                    $"Dispatched {result.Dispatches.Count} tasks, started {result.Processes.Tasks.Count} processes.");
            else
                GoalOperationJournal.Failed(dir, goal, "conductor:dispatch", outcome.Reason!);
            return outcome;
        }
        _dispatchAndStart = (goal, policy) => DispatchAndStart(goal, policy, null);
        _dispatchWithWorkspaceOwnership = DispatchAndStart;

        DispatchStartOutcome StartRecordedDispatches(Goal goal, ConductorAutonomyPolicy policy, GoalEvidenceOperationScope? workspaceOwnership)
        {
            using var evidenceMutationLease = workspaceOwnership is null ? _tryAcquireEvidenceMutationLease(goal, "conductor:dispatch-start") : null;
            if (evidenceMutationLease is null && workspaceOwnership is null)
            {
                return DispatchStartOutcome.Deferred(
                    $"Goal evidence mutation is blocked by concurrent acceptance or replacement for {goal.Id.Value}.");
            }
            GoalOperationJournal.Begin(dir, goal, "conductor:dispatch-start", "Starting recorded dispatch.");
            using var dispatchStart = kernel.BeginDispatchStart(goal.Id);
            ProcessBatchExecutionResult result;
            using var dispatchCheckpoint = CriticalDispatchLifecycleCheckpoint.Begin(
                dispatchLifecycleGate, kernel, goal.Id, persistCriticalDispatchStart,
                goalId => DispatchRecordWriteSucceededSink?.Invoke(goalId));
            try
            {
                result = new GoalDispatchOperations().StartDispatches(
                    kernel, workspace, goal,
                    profiles: profiles,
                    checkpointBeforeWorkerStart: FindingEvidenceContinuationCoordinator.FindingEvidenceDispatchCheckpoint(this, dispatchCheckpoint),
                    readCurrentInterruptedDispatchState: readCurrentInterruptedDispatchState,
                    conductorPolicy: policy,
                    recordDurableGoalBaseline: RecordDurableGoalBaseline,
                    providerAvailability: ProviderAvailabilityResolver.ForWorkspace(workspace, profiles, _utcNow, providerStatusAdapters));
            }
            catch (DispatchRecordWriteException ex) when (ex.PreservesAuthoritativeState)
            {
                var reason = ex.InnerException?.Message ?? ex.Message;
                GoalOperationJournal.Failed(dir, goal, "conductor:dispatch-start", reason);
                return DispatchStartOutcome.Deferred(reason);
            }
            catch (Exception ex) when (ex is not (DispatchRecordWriteException or ProviderCliTestHostLaunchException))
            {
                var mapped = DispatchStartOutcome.FromDispatchException(
                    ex,
                    "Recorded dispatch start failed");
                if (mapped.Category == DispatchStartOutcomeCategory.Deferred)
                    return mapped;

                GoalOperationJournal.Failed(dir, goal, "conductor:dispatch-start", mapped.Reason!);
                return mapped;
            }

            var outcome = ClassifyRecordedDispatchStartForConductor(result);
            if (outcome.Category == DispatchStartOutcomeCategory.RecoverableSandboxPrep)
            {
                GoalOperationJournal.Failed(dir, goal, "conductor:dispatch-start",
                    $"Recoverable Low-IL sandbox prep action required: {outcome.Reason}");
                return outcome;
            }
            if (outcome.Category == DispatchStartOutcomeCategory.Started)
            {
                GoalOperationJournal.Completed(dir, goal, "conductor:dispatch-start",
                    $"Started {result.Tasks.Count} recorded dispatch process(es).");
                return outcome;
            }

            GoalOperationJournal.Failed(dir, goal, "conductor:dispatch-start", outcome.Reason!);
            return outcome;
        }
        _startRecordedDispatches = (goal, policy) => StartRecordedDispatches(goal, policy, null);
        _startWithWorkspaceOwnership = StartRecordedDispatches;

        _buildServerShutdown = RunRetryOnlyRemediation;

        _runAcceptanceVerification = (goal, stableSlotIndex, stableSlotLease, cancellationToken, attemptOptions) =>
        {
            var worktreePath = GoalWorktrees.TryResolve(dir, goal.Id);
            if (worktreePath is null) return AcceptanceVerificationSummary.Failed;
            var slotSuffix = stableSlotIndex.HasValue ? $" on stable slot {stableSlotIndex.Value}" : string.Empty;
            var acceptanceAttemptStartedAt = DateTimeOffset.UtcNow;
            GoalOperationJournal.Begin(dir, goal, "conductor:acceptance", $"Running acceptance verification{slotSuffix}.");
            var changedFiles = GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(worktreePath, workspace.IntegrationBranch);
            var branchHeadSha = TryResolveGitHead(worktreePath);
            var mainHeadSha = TryResolveGitHead(dir);
            IReadOnlyList<CleanTestBaselineEvidence> baselineEvidence = [];
            var baselineReceipt = CleanTestBaseline.Unattested(mainHeadSha);
            try
            {
                baselineEvidence = GoalOperationJournal.ReadAcceptanceEvidenceForMain(
                    dir,
                    mainHeadSha ?? string.Empty);
                baselineReceipt = CleanTestBaseline.Resolve(
                    baselineEvidence,
                    goal.Id,
                    mainHeadSha ?? string.Empty,
                    mergeBaseSha: null);
                GoalOperationJournal.Begin(
                    dir,
                    goal,
                    "conductor:clean-baseline",
                    "Resolving clean-test baseline from acceptance journals.",
                    mainHeadSha);
                GoalOperationJournal.Completed(
                    dir,
                    goal,
                    "conductor:clean-baseline",
                    CleanTestBaseline.FormatJournalDetail(baselineReceipt),
                    mainHeadSha);
            }
            catch
            {
                baselineReceipt = CleanTestBaseline.Unattested(mainHeadSha);
                try
                {
                    GoalOperationJournal.Failed(
                        dir,
                        goal,
                        "conductor:clean-baseline",
                        CleanTestBaseline.FormatJournalDetail(baselineReceipt),
                        mainHeadSha);
                }
                catch
                {
                    // Baseline observability is advisory; journal failures must not affect the gate.
                }
            }

            try
            {
                ReconcileCleanBaselineAttention(
                    CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory),
                    goal,
                    mainHeadSha,
                    baselineReceipt);
            }
            catch
            {
                // Operator attention is advisory; collaboration failures must not affect the gate.
            }

            AcceptanceVerificationResult verification;
            var cancellationProbeState = new AcceptanceAttemptCancellationProbe(() =>
                GetAcceptanceAttemptCancellationDecision(
                    workspace,
                    goal.Id,
                    attemptInvalidationRecorded: () =>
                        _parallelAcceptanceAttemptCoordinator.TryGetLiveInvalidatedAttempt(
                            goal.Id.Value,
                            out _)));
            try
            {
                var gateProgressEventWriter = new ConductEventLogWriter(
                    workspace.ConductEventsLogPath);
                var executionOptions = attemptOptions with
                {
                    ProjectHomeDirectory = workspace.ProjectHomeDirectoryOrNull,
                    IntegrationBranch = workspace.IntegrationBranch,
                    ProgressSink = progress => AppendGateProgressEvent(gateProgressEventWriter, goal.Id, progress),
                    RemoteLaneEventSink = detail => AppendRemoteLaneEvent(gateProgressEventWriter, goal.Id.Value[..8], detail),
                    CancellationProbe = cancellationProbeState.ShouldCancel,
                    BoundaryCancellationProbe = cancellationProbeState.ShouldCancelNow
                };
                verification = AcceptanceExecutionRunner.RunAttempt(
                    acceptanceVerifier, worktreePath, goal.Id, changedFiles, stableSlotIndex,
                    stableSlotLease, cancellationToken, executionOptions);
            }
            catch (AcceptanceInfrastructureDeferredException ex)
            {
                GoalOperationJournal.AcceptanceBlocked(
                    dir,
                    goal,
                    "conductor:acceptance",
                    $"INFRASTRUCTURE_DEFERRED:{ex.ReasonCode}",
                    branchHeadSha,
                    mainHeadSha,
                    $"Acceptance blocked:INFRASTRUCTURE_DEFERRED:{ex.ReasonCode} for candidate {FormatAcceptanceCandidate(branchHeadSha, mainHeadSha)}: {ex.Message}",
                    acceptanceAttemptStartedAt);
                throw;
            }
            catch (DotnetBuildSlotsBusyException ex)
            {
                GoalOperationJournal.AcceptanceBlocked(
                    dir,
                    goal,
                    "conductor:acceptance",
                    "slot-unavailable",
                    branchHeadSha,
                    mainHeadSha,
                    $"Acceptance blocked:slot-unavailable for candidate {FormatAcceptanceCandidate(branchHeadSha, mainHeadSha)}: {FormatSlotsBusy(ex.SlotsBusy)}",
                    acceptanceAttemptStartedAt);
                throw;
            }
            catch (BuildLockBlockedException ex)
            {
                GoalOperationJournal.AcceptanceBlocked(
                    dir,
                    goal,
                    "conductor:acceptance",
                    "BUILD_LOCK_BLOCKED",
                    branchHeadSha,
                    mainHeadSha,
                    $"Acceptance blocked:BUILD_LOCK_BLOCKED for candidate {FormatAcceptanceCandidate(branchHeadSha, mainHeadSha)}: {FormatBuildLockBlocked(ex.Attribution)}",
                    acceptanceAttemptStartedAt);
                throw;
            }
            catch (OperationCanceledException ex) when (
                cancellationProbeState.CancellationDecision?.ShouldCancel == true)
            {
                var decision = cancellationProbeState.CancellationDecision!;
                GoalOperationJournal.AcceptanceBlocked(
                    dir,
                    goal,
                    "conductor:acceptance",
                    "disposition-cancelled",
                    branchHeadSha,
                    mainHeadSha,
                    $"Acceptance blocked:disposition-cancelled for candidate {FormatAcceptanceCandidate(branchHeadSha, mainHeadSha)}: {decision.Cause}",
                    acceptanceAttemptStartedAt);
                throw new AcceptanceAttemptCancelledException(decision, ex);
            }
            var unmetCriteria = verification.Checks?
                .Where(check => !check.Passed)
                .ToArray() ?? [];
            var failedChecks = verification.Checks?
                .Where(check => !check.Advisory && !check.Passed)
                .Select(check => check.Name)
                .ToArray() ?? [];
            var testResultPaths = verification.TestResultPaths ?? verification.Checks?
                .SelectMany(check => check.TestResultPaths ?? [])
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            IReadOnlyList<AcceptanceCheckAttribution>? checkAttributions = null;
            if (!verification.Passed)
            {
                try
                {
                    (baselineReceipt, checkAttributions) = AttributeAcceptanceFailureWithExecutedBaseline(
                        baselineReceipt,
                        failedChecks,
                        baselineEvidence,
                        goal.Id,
                        mainHeadSha ?? string.Empty,
                        verification.Checks);
                }
                catch
                {
                    baselineReceipt = CleanTestBaseline.Unattested(mainHeadSha);
                    checkAttributions = failedChecks
                        .Select(check => new AcceptanceCheckAttribution(
                            check,
                            AcceptanceFailureOrigin.Unattributed,
                            $"no baseline evidence at main {FormatShortSha(mainHeadSha)}"))
                        .ToArray();
                }
            }
            if (verification.Passed)
                GoalOperationJournal.AcceptancePassed(dir, goal, "conductor:acceptance", branchHeadSha, mainHeadSha,
                    unmetCriteria.Length == 0
                        ? $"Acceptance passed for candidate {FormatAcceptanceCandidate(branchHeadSha, mainHeadSha)} (exit {verification.ExitCode})."
                        : $"Acceptance passed for candidate {FormatAcceptanceCandidate(branchHeadSha, mainHeadSha)} (exit {verification.ExitCode}) with {unmetCriteria.Length} unmet advisory criterion/criteria.",
                    acceptanceAttemptStartedAt,
                    GoalOperationJournal.TryExtractBaseBuildCacheReceipt(verification));
            else if (failedChecks.Any(IsBlockingTimeoutCheck))
                GoalOperationJournal.AcceptanceBlocked(dir, goal, "conductor:acceptance", "timeout", branchHeadSha, mainHeadSha,
                    $"Acceptance blocked:timeout for candidate {FormatAcceptanceCandidate(branchHeadSha, mainHeadSha)} (exit {verification.ExitCode}).{FormatFailureTail(verification.OutputTail)}",
                    acceptanceAttemptStartedAt,
                    GoalOperationJournal.TryExtractBaseBuildCacheReceipt(verification),
                    failedChecks);
            else
                GoalOperationJournal.AcceptanceFailed(dir, goal, "conductor:acceptance", branchHeadSha, mainHeadSha,
                    $"Acceptance failed for candidate {FormatAcceptanceCandidate(branchHeadSha, mainHeadSha)} (exit {verification.ExitCode}).{FormatFailureTail(verification.OutputTail)}",
                    acceptanceAttemptStartedAt,
                    GoalOperationJournal.TryExtractBaseBuildCacheReceipt(verification),
                    failedChecks);
            return ClassifyInheritedBaselineApparatus(AcceptanceVerificationSummary.FromVerification(
                verification, unmetCriteria, failedChecks, branchHeadSha, mainHeadSha, testResultPaths, checkAttributions,
                verification.Passed ? null : CleanTestBaseline.FormatFailureAttestation(baselineReceipt)));
        };

        var findingEvidenceExecutor = new FocusedFindingEvidenceExecutor(workspace, acceptanceVerifier);
        _runFocusedEvidence = (goal, request, stableSlotLease, cancellationToken) =>
            findingEvidenceExecutor.Run(goal, request, stableSlotLease, runBaselineArm: false, cancellationToken);
        _runDualArmFocusedEvidence = (goal, request, stableSlotLease, cancellationToken) =>
            findingEvidenceExecutor.Run(goal, request, stableSlotLease, runBaselineArm: true, cancellationToken);
        _runNegativeControlFocusedEvidence = (goal, request, lease, baseline, token, mode, paths, mutation, continuation) =>
            findingEvidenceExecutor.Run(goal, request, lease, baseline, token, mode, paths, mutation, continuation);
        RunKeyedFocusedEvidence = (goal, target, request, lease, baseline, token, mode, paths, mutation, continuation) =>
            findingEvidenceExecutor.Run(goal, request, lease, baseline, token, mode, paths, mutation, continuation, target);
        ResolveKeyedEvidenceTarget = (goal, key) =>
            KeyedRepositoryEvidenceTarget.TryResolve(goal, key, OrchestratorProjectRegistry.CreateDefault());
        _focusedEvidenceRunnerConfigured = true;

        _retryTask = (goalId, taskId, message, retryRoundKind, cause) =>
            kernel.RetryTaskAutomatically(goalId, taskId, message, retryRoundKind: retryRoundKind, retryCause: cause);
        _retryTaskWithCauseReceipt = (goalId, taskId, message, retryRoundKind, cause, receipt) =>
            kernel.RetryTaskAutomatically(goalId, taskId, message, cause, retryRoundKind: retryRoundKind, retryCauseReceipt: receipt);
        AddPreReviewTester = (goalId, reason) => PreReviewTesterInsertion.Add(kernel, agents, goalId, reason);
        _findingStagnationKernel = kernel;
        _workerBuildRecoveryRetry = kernel.RetryTaskAfterWorkerBuildCheckRecovery;
        ConfigureDeveloperCompletionStructuralPreflightRetry(kernel);
        _recordTaskNote = (goalId, taskId, message) => kernel.RecordTaskNote(goalId, taskId, message);
        _recordFindingEvidenceRequest = (goalId, taskId, message) => kernel.RecordFindingEvidenceRequest(goalId, taskId, message);
        _recordFindingEvidenceRun = (goalId, taskId, message) => kernel.RecordFindingEvidenceRun(goalId, taskId, message);
        _checkpointFindingEvidenceRun = persistCriticalDispatchStart is null
            ? _recordFindingEvidenceRun
            : (goalId, taskId, message) => FindingRoundBatchAccounting.CheckpointRun(kernel.GetGoal(goalId), taskId,
                message, _utcNow(), () => persistCriticalDispatchStart(kernel, [goalId]), _ => { });
        WritePostIntegrationFindingEvidenceEvent = null;
        CheckpointFindingEvidenceCompletion = persistCriticalDispatchStart is null ? null : goalId => persistCriticalDispatchStart(kernel, [goalId]);
        PreTesterRecorder = new((gid, tid, entry, message) => kernel.RecordFindingEvidenceRequest(gid, tid, entry, message),
            (gid, tid, entry, message) => kernel.RecordFindingEvidenceRun(gid, tid, entry, message));
        _recordFindingEvidenceSuppressed = (goalId, taskId, candidateSha, blockerIds, requestId, owner, reason, identity) =>
            kernel.RecordFindingEvidenceSuppressed(
                goalId, taskId, candidateSha, blockerIds, requestId, owner, reason, identity);
        _recordFindingEvidenceOutcome = (goalId, taskId, stableId, outcome, receipt) =>
            kernel.RecordFindingEvidenceOutcome(goalId, taskId, stableId, outcome, receipt);
        _recordFindingEvidenceRequestDispositions = (goalId, taskId, dispositions) =>
            kernel.RecordFindingEvidenceRequestDispositions(goalId, taskId, dispositions);
        _recordPreReviewEvidence = (goalId, taskId, receipt) =>
            kernel.RecordPreReviewEvidence(goalId, taskId, receipt);
        _recordPreReviewMappingEscalationSuppressed = (goalId, taskId, candidateSha, suppressedCount) =>
            kernel.RecordPreReviewMappingEscalationSuppressed(goalId, taskId, candidateSha, suppressedCount);
        _recordCriterionRetryFeedback = kernel.RecordCriterionRetryFeedback;
        _clearCriterionRetryFeedback = kernel.ClearCriterionRetryFeedback;
        _recordAcceptanceFailure = (
            goal,
            failedChecks,
            branchHeadSha,
            mainHeadSha,
            checkAttributions,
            baselineAttestation) =>
            kernel.RecordAcceptanceFailure(
                goal.Id,
                failedChecks,
                branchHeadSha,
                mainHeadSha,
                checkAttributions,
                baselineAttestation);
        _clearAcceptanceFailure = goal => kernel.ClearAcceptanceFailure(goal.Id);
        _normalizeLifecycleState = (goal, reason) => TerminalGoalDispatchableDesyncCheck.Normalize(kernel, goal, reason, _utcNow());
        _plannerEvidenceReadiness = new(kernel);
        _recordMissingBranchRetirement = RecordMissingBranchRetirement;

        _runAdvisorySemanticAcceptance = (_, _) => { };

        _integrateMainBeforeDeveloperDispatch = (_conflictIntegration = new ConductorConflictIntegration(kernel, dir, workspace.IntegrationBranch, RetryDeveloperWithAcceptedFeedback, new RatchetConflictDispatchIntegration(kernel, dir, workspace.IntegrationBranch, workspace.ConductEventsLogPath, projectHomeDirectory: workspace.ProjectHomeDirectoryOrNull, statePath: workspace.SqliteStatePath).IntegrateMainBeforeDeveloperDispatch, projectHomeDirectory: workspace.ProjectHomeDirectoryOrNull, statePath: workspace.SqliteStatePath)).IntegrateMainBeforeDeveloperDispatch;
        _integrateMainBeforeReadOnlyDispatch = new FailedRoundCheckpointPreDispatch(kernel, dir, workspace.IntegrationBranch).IntegrateMainBeforeReadOnlyDispatch;
        _recordPreDispatchIntegrationReceipt = new PreDispatchIntegrationReceiptRecorder(kernel).Record;
        _rebaseOntoMain = goal => RatchetConflictDispatchIntegration.MergeMainBeforeLanding(kernel, dir, goal, CreateAdditiveConflictMergeOptions(kernel, goal, workspace.ConductEventsLogPath), workspace.IntegrationBranch);
        PreLandingMergeConflictProbe = goal => GoalWorktrees.ProbeAdditiveConflictMerge(dir, goal.Id, CreateAdditiveConflictMergeOptions(kernel, goal, workspace.ConductEventsLogPath).FrozenPaths, workspace.IntegrationBranch);
        PreLandingMergeConflictKeyReader = goal => PreLandingMergeConflictProbeCache.ReadKey(dir, goal.Id, CreateAdditiveConflictMergeOptions(kernel, goal, workspace.ConductEventsLogPath).FrozenPaths, workspace.IntegrationBranch);
        _recheckPreLandingRebaseConflict = goal =>
        {
            var worktreePath = GoalWorktrees.TryResolve(dir, goal.Id);
            if (worktreePath is null)
            {
                return new LandingEscalationRecheckResult(
                    ConditionResolved: false,
                    Status: "MissingWorktree",
                    Observation: $"Goal branch {goal.Id.Value[..8]} has no registered worktree.",
                    EvidenceFingerprint: "worktree=missing");
            }

            var evidence = ReadLandingRecheckEvidence(worktreePath, workspace.IntegrationBranch);
            return ClassifyPreLandingRebaseConflict(
                () => new WorkerGitContext().ReadReviewerMergeTreeStatus(
                    worktreePath,
                    evidence.MainHead,
                    evidence.BranchHead),
                evidence.Fingerprint);
        };

        _land = (goal, policy) =>
        {
            GoalOperationJournal.Begin(dir, goal, "conductor:land", "Landing goal via integration branch.");
            var result = LandingExecutor.Execute(
                kernel,
                goal,
                workspace,
                policy,
                eventWriter,
                LandingMutationBlocker);
            if (result.MainAdvanced)
                GoalOperationJournal.Completed(dir, goal, "conductor:land", result.Message);
            else
                GoalOperationJournal.Failed(dir, goal, "conductor:land", result.Message);
            RefreshJournal(goal.Id);
            return result;
        };

        _afterSuccessfulLanding = (goal, result) =>
        {
            if (!result.MainAdvanced)
            {
                return;
            }

            RemoteGitMirror.EnqueueAfterLanding(dir, goal);
            RemoteGitMirror.TryStartBackgroundProcessing(kernel, dir, goal.Id, _integrationBranch);
            RefreshJournal(goal.Id);

            if (goal.SourceBacklogItemId is null)
            {
                return;
            }

            GoalOperationJournal.Begin(dir, goal, "conductor:backlog-close", "Closing linked source backlog item.");
            var closed = GoalLandingPostActions.AutoCloseSourceBacklogItem(
                goal,
                workspace.BacklogStorePath,
                Console.WriteLine,
                kernel,
                dir,
                stateDbPath: workspace.SqliteStatePath);
            GoalOperationJournal.Completed(dir, goal, "conductor:backlog-close",
                closed ? "Closed linked source backlog item." : "No linked source backlog item closed.");
            RefreshJournal(goal.Id);
        };

        _record = goal =>
        {
            GoalOperationJournal.Begin(dir, goal, "conductor:record", "Recording to SQLite dogfood log.");
            GoalLandingPostActions.RecordDogfoodEntry(goal, dir, workspace.DogfoodLogStorePath, Console.WriteLine);
            GoalOperationJournal.Completed(dir, goal, "conductor:record", workspace.DogfoodLogStorePath);
            RefreshJournal(goal.Id);
        };

        _cleanup = goal =>
        {
            GoalOperationJournal.Begin(dir, goal, "conductor:cleanup", "Deferred goal cleanup scheduled for terminal sweep.");
            var cleanupBackoff = GoalWorktrees.RecordGoalCleanupNeeded(
                dir,
                goal.Id,
                "remove:conductor-deferred",
                _cohortCleanupHooks);
            var path = GoalWorktrees.WorktreePath(dir, goal.Id);
            var message = cleanupBackoff is null
                ? "Workspace cleanup deferred to terminal sweep."
                : $"Workspace cleanup deferred to terminal sweep: {GoalWorktrees.FormatCleanupBackoff(cleanupBackoff)}";
            GoalOperationJournal.Failed(dir, goal, "conductor:cleanup", message);
            RefreshJournal(goal.Id);
            return new GoalWorktreeRemoveResult(
                message,
                path,
                [],
                $"conduct {goal.Id.Value[..8].ToLowerInvariant()} --loop",
                CleanupBackoff: cleanupBackoff);
        };
        _completeGoal = goal => kernel.CompleteGoal(goal.Id, "Conductor completed goal after durable landing, recording, and cleanup evidence.");

        _resolveParkedWaitEscalations = (goal, state) =>
            OperatorInbox.ResolveParkedWaitLandingEscalationsAsync(workspace, goal, state).GetAwaiter().GetResult();
        _writeEscalation = CreateEscalationWriter(workspace, eventWriter);

        _classifyChangeRisk = goal => _changeRiskMemo.Classify(dir, workspace.IntegrationBranch, GoalWorktrees.BranchName(goal.Id));
        _emptyOutputBackoffDelay = Thread.Sleep;
        _recoverSandboxPrep = action => action.Execute();
        _evaluateReadiness = goal => EvaluateConductorReadiness(kernel, goal, agents, profiles, DateTimeOffset.UtcNow, Application.InventoryAssignedDispatchAgents.LoadForGoal(workspace, goal), dir, integrationBranch: workspace.IntegrationBranch);
        (_getLandingFileScopes, _prepareRecoveryFailureSourceChangedPaths) =
            LandingFileScopeLoaders.Create(dir, workspace.IntegrationBranch, InferRecordedFileScopes);
        EnvironmentGate = EnvironmentContractGate.ForWorkspace(kernel, workspace, agents, profiles);
        MainDriftDispatchIntegration.Configure(this, kernel, workspace, agents, profiles, _utcNow, providerStatusAdapters);
        FailureDiagnosis = AttributedFailureDiagnosisCoordinator.ForWorkspace(kernel, workspace, agents);
        SliceBatchAdmissionEvaluator = new SliceBatchAdmissionEvaluator(
            () => kernel.Goals,
            goal =>
            {
                var worktreePath = GoalWorktrees.TryResolve(dir, goal.Id);
                return worktreePath is null
                    ? null
                    : GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(worktreePath, workspace.IntegrationBranch);
            },
            kernel.RecordGoalPolicyDecision, new SliceBatchSiblingDependencyCoordinator(dir));
        SliceBatchParentExecutionGuard = new SliceBatchParentExecutionGuard(() => kernel.Goals);
        _isVerificationGateSatisfied = goal => kernel.BuildVerificationGate(goal.Id).IsSatisfied;
        _gateReadyCandidateProjector = GateReadyCandidateProjector.CreateForRepository(dir, workspace.IntegrationBranch);
        _getPreReviewEvidenceContext = goal => ConductorTickStepLedger.MeasureWithinWalk("walk-candidate-context", () => BuildPreReviewEvidenceContext(goal, dir, workspace.IntegrationBranch, WorkerTargetHomeFactory.For(OrchestratorHome.ResolveForLaunch(workspace.ExecutionDirectory), workspace), workspace.OrchestratorDirectory, _testImpactPlanMemo, EvidenceBuildObserver));
        _getPreReviewCandidateSha = goal => ConductorTickStepLedger.MeasureWithinWalk("walk-candidate-context", () => GoalTargetImpactPlanScope.ResolveCandidateSha(goal, dir));
        RecoveryCandidateRevision = goal => GoalWorktrees.TryResolve(dir, goal.Id) is { } worktree ? TryResolveGitHead(worktree) : null;
        _getFindingEvidenceEngineSettings = goal => AcceptanceGateEngineSettings.Load(
            GoalWorktrees.TryResolve(dir, goal.Id) ?? dir, workspace.ProjectHomeDirectoryOrNull);
        _parallelAcceptanceAttemptCoordinator.ProjectHomeDirectory = workspace.ProjectHomeDirectoryOrNull;
        if (PullRequestLandingDelivery.Applies(workspace))
            PullRequestDeliveryTracker = new(kernel, workspace, new GitHubPullRequestStatusReader(new ForgeProcessRunner()),
                new ForgeProcessRunner(), CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory),
                eventWriter, refreshJournal: RefreshJournal, mutationBlocker: () => LandingMutationBlocker?.Invoke(),
                landingSink: receipt => SuccessfulLandingSink?.Invoke(receipt), acceptanceAttempts: _parallelAcceptanceAttemptCoordinator, conflictCheck: PullRequestReviewConflictCheck.CreateDefault(workspace));
        ConductorGateAttention.Configure(this, workspace, acceptanceVerifier, goal => PassedGateRegateAdmission.Resolve(
            goal, _parallelAcceptanceAttemptCoordinator.TryReadLatest(goal.Id.Value), _resolveAcceptanceHeads(goal).BranchHeadSha));
        RefreshHeldGateReceipts = goals => PassedReceiptManifestInvalidation.CheckAll(goals,
            _parallelAcceptanceAttemptCoordinator, dir, goal => _resolveAcceptanceHeads(goal).BranchHeadSha);
        _resolveFindingEvidenceSiblingClasses = (goal, project, requestedClass) =>
            ConductorTickStepLedger.MeasureWithinWalk("walk-finding-sibling-classes", () => FocusedEvidenceSiblingExpansionBound.Shared.Resolve(
                GoalWorktrees.TryResolve(dir, goal.Id) ?? dir,
                project, requestedClass,
                worktree => GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(worktree, workspace.IntegrationBranch)).KeptSiblings);
        RecoverMergeTrainLandingEffects(kernel, workspace, eventWriter, _mergeTrainAcceptanceStore);
    }

    internal static LandingEscalationRecheckResult ClassifyPreLandingRebaseConflict(
        Func<ReviewerMergeTreeStatus> readMergeTree,
        string evidenceFingerprint)
    {
        ReviewerMergeTreeStatus mergeTree;
        try
        {
            mergeTree = readMergeTree();
        }
        catch (ReviewerMergeTreeStatusException ex) when (!ex.GitProcessStarted)
        {
            return new LandingEscalationRecheckResult(
                ConditionResolved: false,
                Status: "GitMergeTreeCouldNotStart",
                Observation: ex.Message,
                EvidenceFingerprint: evidenceFingerprint,
                TerminalUnsatisfiable: true);
        }

        return mergeTree.IsClean
            ? new LandingEscalationRecheckResult(
                ConditionResolved: true,
                Status: "MergeTreeClean",
                Observation: "Read-only merge-tree check found no conflict with main.",
                EvidenceFingerprint: evidenceFingerprint)
            : new LandingEscalationRecheckResult(
                ConditionResolved: false,
                Status: "MergeTreeConflict",
                Observation: $"Read-only merge-tree check still conflicts with main: {string.Join(", ", mergeTree.ConflictPaths)}",
                EvidenceFingerprint: evidenceFingerprint);
    }

    internal static DeveloperBranchIntegrationResult IntegrateMainBeforeDeveloperDispatch(
        string executionDirectory,
        Goal goal, string integrationBranch) => IntegrateMainBeforeDispatch(executionDirectory, goal, AgentRole.Developer, integrationBranch);

    internal ConductorDriver(
        Func<Goal, GoalLifecycleFacts> getFacts,
        Func<int> getRunningPaidWorkerCount,
        Func<Goal, string> createWorkspace,
        Func<Goal, DispatchStartOutcome> dispatchAndStart,
        Func<Goal, DispatchStartOutcome>? startRecordedDispatches,
        Action? buildServerShutdown,
        Func<Goal, AcceptanceVerificationSummary> runAcceptanceVerification,
        Action<Goal, AcceptanceVerificationSummary>? runAdvisorySemanticAcceptance,
        Func<GoalId, TaskId, string, TaskSpec>? retryTask,
        Action<GoalId, TaskId, string>? recordTaskNote,
        Func<GoalId, TaskId, IReadOnlyList<string>, int>? recordCriterionRetryFeedback,
        Action<GoalId, TaskId>? clearCriterionRetryFeedback,
        Func<Goal, GoalWorktreeRebaseResult> rebaseOntoMain,
        Func<Goal, ConductorAutonomyPolicy, LandingResult> land,
        Action<Goal, LandingResult>? afterSuccessfulLanding,
        Action<Goal> record,
        Func<Goal, GoalWorktreeRemoveResult> cleanup,
        Action<Goal, GoalLifecycleState, string> writeEscalation,
        Func<Goal, ChangeRiskTier?> classifyChangeRisk,
        Action<TimeSpan>? emptyOutputBackoffDelay = null,
        Func<Goal, DispatchReadinessVerdict>? evaluateReadiness = null,
        Action<Goal, IReadOnlyList<string>, string?, string?>? recordAcceptanceFailure = null,
        Action<
            Goal,
            IReadOnlyList<string>,
            string?,
            string?,
            IReadOnlyList<AcceptanceCheckAttribution>?,
            string?>? recordAcceptanceFailureWithAttribution = null,
        Action<Goal>? clearAcceptanceFailure = null,
        Action<Goal>? completeGoal = null,
        Func<Goal, string, bool>? normalizeLifecycleState = null,
        Func<WorkerSandboxPrepRecoverableAction, bool>? recoverSandboxPrep = null,
        Action<Goal, string>? recordMissingBranchRetirement = null,
        Func<Goal, IReadOnlyList<string>>? getLandingFileScopes = null,
        Func<Goal, int?, AcceptanceVerificationSummary>? runAcceptanceVerificationWithSlot = null,
        Func<Goal, int?, DotnetBuildEnvironmentLease?, CancellationToken, AcceptanceVerificationSummary>? runAcceptanceVerificationWithLease = null,
        Func<bool>? hasGateReadyGoal = null,
        ConductorParallelAcceptanceAttemptCoordinator? parallelAcceptanceAttemptCoordinator = null,
        Func<Goal, string, FocusedEvidenceRunResult>? runFocusedEvidence = null,
        Action<GoalId, TaskId, string>? recordReviewerEvidenceRequestReceived = null,
        Action<GoalId, TaskId, string>? recordReviewerEvidenceRunRecorded = null,
        Func<GoalId, TaskId, string, RetryRoundKind?, TaskSpec>? retryTaskWithRoundKind = null,
        Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, TaskSpec>? retryTaskWithCause = null,
        Func<Goal, string?>? tryBuildAwaitingClarificationEscalationReason = null,
        Func<Goal, int>? getAcceptanceSlotCount = null,
        Func<int>? getWorkerAdmissionCapacity = null,
        Func<Goal, GoalLifecycleState, string, LandingEscalationWriteResult>? writeEscalationWithResult = null,
        Func<Goal, PreReviewEvidenceContext>? getPreReviewEvidenceContext = null,
        Action<GoalId, TaskId, PreReviewEvidenceReceipt>? recordPreReviewEvidence = null,
        Action<GoalId, TaskId, string, int>? recordPreReviewMappingEscalationSuppressed = null,
        ConductorParallelAcceptanceAttemptCoordinator? focusedEvidenceAttemptCoordinator = null,
        Func<Goal, LandingEscalationRecheckResult>? recheckPreLandingRebaseConflict = null,
        Action<GoalId, TaskId, string, FindingEvidenceOutcome, FindingEvidenceReceipt?>? recordFindingEvidenceOutcome = null,
        Action<GoalId, TaskId, IReadOnlyList<FindingEvidenceRequestDisposition>>? recordFindingEvidenceRequestDispositions = null,
        Action<GoalId, TaskId, string>? recordFindingEvidenceRequest = null,
        Action<GoalId, TaskId, string>? recordFindingEvidenceRun = null,
        Action<GoalId, TaskId, string, IReadOnlyList<string>, string, AgentRole, string, string>? recordFindingEvidenceSuppressed = null,
        Func<Goal, AcceptanceGateEngineSettings>? getFindingEvidenceEngineSettings = null,
        Func<Goal, string, string, IReadOnlyList<string>>? resolveFindingEvidenceSiblingClasses = null,
        Func<Goal, bool>? isVerificationGateSatisfied = null,
        GateReadyCandidateProjector? gateReadyCandidateProjector = null,
        Func<
            ConductorMergeTrainSelection,
            IReadOnlyList<Goal>,
            ConductorAutonomyPolicy,
            ConductorMergeTrainRunResult>? runMergeTrain = null,
        Func<Goal, string, IDisposable?>? tryAcquireEvidenceMutationLease = null,
        Func<Goal, DeveloperBranchIntegrationResult>? integrateMainBeforeDeveloperDispatch = null,
        Func<Goal, ReconcileAcceptanceLeaseState?>? getEvidenceMutationLease = null,
        Func<Goal, (string? BranchHeadSha, string? MainHeadSha)>? resolveAcceptanceHeads = null,
        Func<DateTimeOffset>? utcNow = null, string? executionDirectory = null, Action<string, string>? acceptanceEventSink = null,
        Action<TimeSpan>? noTickAcceptancePollDelay = null, TimeSpan? noTickAcceptancePollTimeout = null,
        Func<Goal, GoalEvidenceOperationStart>? tryBeginDeveloperIntegrationEvidenceOperation = null,
        Func<Goal, GoalEvidenceLeaseFact?>? tryRecoverTerminalDeveloperIntegrationLease = null,
        Func<Goal, TaskId, bool>? reconcileExitedDispatch = null,
        ApparatusRedGate? apparatusRedGate = null,
        Action<Goal, FailedGoalRecoveryDecision>? beforeFailedGoalRecoveryEffect = null,
        Action<Goal, DeveloperBranchIntegrationResult>? recordPreDispatchIntegrationReceipt = null,
        Func<GoalId, TaskId, string, TaskSpec>? workerBuildRecoveryRetry = null,
        Func<GoalId, string>? workerBuildArtifactsPath = null,
        Func<Goal, AgentRole, DeveloperBranchIntegrationResult>? integrateMainBeforeReadOnlyDispatch = null,
        Action<Goal, GoalLifecycleState>? resolveParkedWaitEscalations = null,
        Func<AcceptanceEngineHealthSnapshot?>? readAcceptanceEngineHealth = null,
        AgentOrchestratorKernel? findingStagnationKernel = null,
        Func<Goal, GoalEvidenceOperationScope?>? prepareMissingWorkspace = null,
        Func<Goal, PlannerBriefAmendmentRevisionPendingHold?>? getAmendmentRevisionPending = null,
        Func<Goal, int?, DotnetBuildEnvironmentLease?, CancellationToken, AcceptanceRunExecutionOptions, AcceptanceVerificationSummary>? runAcceptanceVerificationWithOptions = null,
        IGoalAcceptanceVerifier? cohortAcceptanceVerifier = null)
    {
        _prepareMissingWorkspace = prepareMissingWorkspace;
        _cohortAcceptanceVerifier = cohortAcceptanceVerifier;
        _findingStagnationKernel = findingStagnationKernel;
        _apparatusRedGate = apparatusRedGate;
        _getFacts = getFacts;
        _getRunningPaidWorkerCount = getRunningPaidWorkerCount;
        _createWorkspace = createWorkspace;
        _integrateMainBeforeDeveloperDispatch = integrateMainBeforeDeveloperDispatch ?? (_ =>
            new DeveloperBranchIntegrationResult(
                DeveloperBranchIntegrationStatus.Current,
                "Goal branch is current with main.",
                []));
        _integrateMainBeforeReadOnlyDispatch = integrateMainBeforeReadOnlyDispatch;
        _recordPreDispatchIntegrationReceipt = recordPreDispatchIntegrationReceipt ?? ((_, _) => { });
        _dispatchAndStart = (goal, _) => dispatchAndStart(goal);
        _startRecordedDispatches = startRecordedDispatches is null
            ? _dispatchAndStart
            : (goal, _) => startRecordedDispatches(goal);
        _reconcileExitedDispatch = reconcileExitedDispatch ?? ((_, _) => false);
        _beforeFailedGoalRecoveryEffect = beforeFailedGoalRecoveryEffect;
        _workerBuildRecoveryRetry = workerBuildRecoveryRetry;
        _workerBuildArtifactsPath = workerBuildArtifactsPath ?? (goalId => DotnetBuildEnvironmentManager.GoalArtifactsPath(goalId));
        _buildServerShutdown = buildServerShutdown is null
            ? RunRetryOnlyRemediation
            : () => RunInjectedBuildServerShutdown(buildServerShutdown);
        _runAcceptanceVerification = runAcceptanceVerificationWithOptions ?? ((goal, slot, lease, token, _) =>
            runAcceptanceVerificationWithLease is not null ? runAcceptanceVerificationWithLease(goal, slot, lease, token) :
            runAcceptanceVerificationWithSlot is not null ? runAcceptanceVerificationWithSlot(goal, slot) :
            runAcceptanceVerification(goal));
        (_acceptanceEventSink, _noTickAcceptancePollDelay, _noTickAcceptancePollTimeout) = (acceptanceEventSink ?? ((_, _) => { }), noTickAcceptancePollDelay ?? Thread.Sleep, noTickAcceptancePollTimeout ?? DefaultNoTickAcceptancePollTimeout);
        _runAdvisorySemanticAcceptance = runAdvisorySemanticAcceptance ?? ((_, _) => { });
        _runFocusedEvidence = runFocusedEvidence is null
            ? ((_, request, _, _) => new FocusedEvidenceRunResult(
                request,
                Accepted: false,
                Passed: false,
                Summary: "focused evidence runner was not configured",
                Checks: []))
            : ((goal, request, _, _) => runFocusedEvidence(goal, request));
        _runDualArmFocusedEvidence = _runFocusedEvidence;
        _runNegativeControlFocusedEvidence = (goal, request, lease, baseline, token, _, _, _, _) =>
            (baseline ? _runDualArmFocusedEvidence : _runFocusedEvidence)(goal, request, lease, token);
        _focusedEvidenceRunnerConfigured = runFocusedEvidence is not null;
        var contextReader = getPreReviewEvidenceContext ??
            (_ => new PreReviewEvidenceContext(
                CandidateSha: "test-constructor-candidate",
                SelectedFocusedTests: [],
                FocusedRequest: null,
                MappingReason: "test constructor supplied no changed-file mapping",
                NoApplicableTests: true,
                MappingNeedsInput: false));
        _getPreReviewEvidenceContext = goal => ConductorTickStepLedger.MeasureWithinWalk("walk-candidate-context", () => contextReader(goal));
        _getPreReviewCandidateSha = goal => ConductorTickStepLedger.MeasureWithinWalk("walk-candidate-context", () => contextReader(goal).CandidateSha);
        _getFindingEvidenceEngineSettings = getFindingEvidenceEngineSettings ??
            (_ => new AcceptanceGateEngineSettings());
        _resolveFindingEvidenceSiblingClasses = (goal, project, requestedClass) => ConductorTickStepLedger.MeasureWithinWalk("walk-finding-sibling-classes",
            () => resolveFindingEvidenceSiblingClasses?.Invoke(goal, project, requestedClass) ?? []);
        _recordPreReviewEvidence = recordPreReviewEvidence ?? ((_, _, _) => { });
        _recordPreReviewMappingEscalationSuppressed = recordPreReviewMappingEscalationSuppressed ?? ((_, _, _, _) => { });
        _retryTask = retryTaskWithCause
            ?? (retryTaskWithRoundKind
            is not null
                ? ((goalId, taskId, message, roundKind, _) => retryTaskWithRoundKind(goalId, taskId, message, roundKind))
                : retryTask is not null
                    ? ((goalId, taskId, message, _, _) => retryTask(goalId, taskId, message))
                    : ((_, _, _, _, _) => throw new InvalidOperationException("Retry delegate was not configured.")));
        _recordTaskNote = recordTaskNote ?? ((_, _, _) => { });
        _recordFindingEvidenceRequest = recordFindingEvidenceRequest ?? recordReviewerEvidenceRequestReceived ?? ((_, _, _) => { });
        _recordFindingEvidenceRun = recordFindingEvidenceRun ?? recordReviewerEvidenceRunRecorded ?? ((_, _, _) => { });
        _checkpointFindingEvidenceRun = _recordFindingEvidenceRun;
        _recordFindingEvidenceSuppressed = recordFindingEvidenceSuppressed ?? ((_, _, _, _, _, _, _, _) => { });
        _recordFindingEvidenceOutcome = recordFindingEvidenceOutcome ?? ((_, _, _, _, _) => { });
        _recordFindingEvidenceRequestDispositions = recordFindingEvidenceRequestDispositions ?? ((_, _, _) => { });
        _recordCriterionRetryFeedback = recordCriterionRetryFeedback ?? ((_, _, _) => throw new InvalidOperationException("Criterion retry feedback delegate was not configured."));
        _clearCriterionRetryFeedback = clearCriterionRetryFeedback ?? ((_, _) => { });
        _recordAcceptanceFailure = recordAcceptanceFailureWithAttribution
            ?? (recordAcceptanceFailure is null
                ? ((_, _, _, _, _, _) => { })
                : ((goal, checks, branch, main, _, _) =>
                    recordAcceptanceFailure(goal, checks, branch, main)));
        _clearAcceptanceFailure = clearAcceptanceFailure ?? (_ => { });
        _rebaseOntoMain = rebaseOntoMain;
        _recheckPreLandingRebaseConflict = recheckPreLandingRebaseConflict ?? (_ =>
            new LandingEscalationRecheckResult(
                ConditionResolved: false,
                Status: "NotConfigured",
                Observation: "Landing escalation conflict recheck was not configured.",
                EvidenceFingerprint: "recheck=not-configured"));
        _land = land;
        _afterSuccessfulLanding = afterSuccessfulLanding ?? ((_, _) => { });
        _record = record;
        _cleanup = cleanup;
        _completeGoal = completeGoal ?? (_ => { });
        _resolveParkedWaitEscalations = resolveParkedWaitEscalations ?? ((_, _) => { });
        _writeEscalation = (goal, state, reason, _) =>
        {
            if (writeEscalationWithResult is not null) return writeEscalationWithResult(goal, state, reason);
            writeEscalation(goal, state, reason);
            return LandingEscalationWriteResult.CompletedWithoutExternalSinks;
        };
        _classifyChangeRisk = classifyChangeRisk;
        _emptyOutputBackoffDelay = emptyOutputBackoffDelay ?? Thread.Sleep;
        _evaluateReadiness = evaluateReadiness ?? (goal =>
            DispatchReadinessRules.HasAssignedDispatchCandidates(goal)
                ? new DispatchReadinessReady()
                : new DispatchReadinessBlocked("No assigned dispatch candidates"));
        _normalizeLifecycleState = normalizeLifecycleState ?? ((_, _) => false);
        _plannerEvidenceReadiness = PlannerEvidenceReadiness.ForTick(getAmendmentRevisionPending, () => _conductorTickKernel);
        _recoverSandboxPrep = recoverSandboxPrep ?? (action => action.Execute());
        _recordMissingBranchRetirement = recordMissingBranchRetirement ?? ((_, _) => { });
        _getLandingFileScopes = goal => ConductorTickStepLedger.MeasureWithinWalk("walk-changed-files", () => (getLandingFileScopes ?? InferRecordedFileScopes)(goal));
        _prepareRecoveryFailureSourceChangedPaths = goal => () => _getLandingFileScopes(goal);
        _isVerificationGateSatisfied = isVerificationGateSatisfied ?? (_ => false);
        _gateReadyCandidateProjector = gateReadyCandidateProjector;
        _startCohortGateBackground = action =>
        {
            _ = Task.Run(action);
        };
        _runMergeTrainOverride = runMergeTrain;
        _getAcceptanceSlotCount = getAcceptanceSlotCount ?? (_ => ConductorBatchLoop.DefaultParallelAcceptanceCapacity);
        _getWorkerAdmissionCapacity = getWorkerAdmissionCapacity ?? (() => ConductorBatchLoop.WorkerAdmissionCapacity);
        _hasGateReadyGoal = hasGateReadyGoal ?? (() => false);
        _tryBuildAwaitingClarificationEscalationReason =
            tryBuildAwaitingClarificationEscalationReason ?? (_ => null);
        _tryAcquireEvidenceMutationLease =
            tryAcquireEvidenceMutationLease ?? ((_, _) => NoopEvidenceMutationLease.Instance);
        _tryBeginDeveloperIntegrationEvidenceOperation = tryBeginDeveloperIntegrationEvidenceOperation;
        _tryRecoverTerminalDeveloperIntegrationLease = tryRecoverTerminalDeveloperIntegrationLease;
        _getEvidenceMutationLease = getEvidenceMutationLease ?? (_ => null);
        _resolveAcceptanceHeads = resolveAcceptanceHeads ?? (_ => (null, null));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _executionDirectory = executionDirectory;
        _readAcceptanceEngineHealth = readAcceptanceEngineHealth ?? (() => null);
        _integrationBranch = TrunkBranchName.Default;
        _parallelAcceptanceEnabled =
            runAcceptanceVerificationWithSlot is not null ||
            runAcceptanceVerificationWithLease is not null;
        _parallelAcceptanceAttemptCoordinator = parallelAcceptanceAttemptCoordinator
            ?? OwnedChildAttemptCoordinatorFactory.CreateInline("conductor-acceptance-attempts", _integrationBranch);
        _focusedEvidenceAttemptCoordinator = focusedEvidenceAttemptCoordinator
            ?? OwnedChildAttemptCoordinatorFactory.CreateInline("conductor-focused-evidence-attempts", _integrationBranch);
    }

    internal ConductorParallelAcceptanceAttemptCoordinator ParallelAcceptanceAttemptCoordinator =>
        _parallelAcceptanceAttemptCoordinator;

    internal string? ExecutionDirectory => _executionDirectory;

    internal bool ParallelAcceptanceEnabled => _parallelAcceptanceEnabled;

    internal int GetAcceptanceSlotCount(Goal goal) => _getAcceptanceSlotCount(goal);

    internal void BeginTick(AgentOrchestratorKernel? kernel = null, int tick = 0, ISet<GoalId>? changedGoalIds = null,
        Func<Goal, bool>? isFallbackAcceptanceWaiterEligible = null)
    {
        (_isConductorTick, _conductorTickKernel, _conductorTick, _changedGoalIdsThisTick) = (true, kernel, tick, changedGoalIds);
        _isFallbackAcceptanceWaiterEligible = isFallbackAcceptanceWaiterEligible;
        _soloRepairTickRevisions.BeginTick(tick);
        this.ObserveDueSoloRepairWaits();
        if (kernel is not null) _recoveryFailureSourceChangedPaths.RetainLiveGoals(kernel.Goals);
        _buildServerShutdownRanThisTick = false;
        SliceBatchParentExecutionGuard?.BeginTick();
        SliceBatchAdmissionEvaluator?.BeginTick();
        if (_mergeTrainCensusRecoveryPending && _cohortKernel is { } cohort &&
            _cohortWorkspace is { } workspace && _cohortEventWriter is { } writer && _mergeTrainAcceptanceStore is { } store)
            RecoverMergeTrainLandingEffects(cohort, workspace, writer, store);
    }

    internal IDisposable BeginTestImpactPlanTick() => _soloRepairTickRevisions.ActivateForTick(TestImpactPlanMemoFactory(), memo => _testImpactPlanMemo = memo);

    internal static DispatchStartOutcome ClassifySubscriptionStartForConductor(SubscriptionStartResult result)
    {
        if (DispatchStartClassifier.ClassifyProcessStart(result.Processes, FormatReadyBlockedDiagnostic) is { } outcome)
            return outcome;

        var reason = result.Dispatches.Count == 0
            ? DescribeEmptyBatch(result.ParallelPlan, result.BlockedDiagnostics)
            : FormatPreparedDispatchWithoutStart(result);
        return result.Dispatches.Count == 0
            ? DispatchStartOutcome.EmptyBatch(reason)
            : DispatchStartOutcome.SpawnFailed(reason);
    }

    internal static DispatchStartOutcome ClassifyRecordedDispatchStartForConductor(ProcessBatchExecutionResult result) =>
        DispatchStartClassifier.ClassifyRecordedStart(result, FormatReadyBlockedDiagnostic);

    internal Func<Goal, SoloAcceptanceConsumptionContext?>? SoloAcceptanceContextReader { get; set; }
    internal EnvironmentContractGate? EnvironmentGate { get; set; }
    internal AttributedFailureDiagnosisCoordinator? FailureDiagnosis { get; set; }

    public ConductorAdvanceResult AdvanceOnce(
        Goal goal,
        ConductorAutonomyPolicy policy,
        string? runningHoldReason = null)
        => ConductorTickStepLedger.MeasureWalkAdvance(goal.Id, () => _executionDirectory is { } root && GitRefFileResolver.TryResolve(GoalWorktrees.WorktreePath(root, goal.Id), "HEAD", out var revision) ? revision : null, () => ConductorTickStepLedger.MeasureWithinWalk("walk-hold-entry-gates", () => AdvanceCore(goal, policy, runningHoldReason)));
    internal ConductorAdvanceResult? ReconcileSoloRepairOnPass(Goal goal, string goalPrefix, ConductorAutonomyPolicy policy) => _soloBaselineRepair?.TryAdvanceOnPass(goal, goalPrefix, policy, _soloBaselineRepair.OwningPass.ForTick(_isConductorTick, _conductorTick), CohortAttributionRevisionReader);
    internal ConductorAdvanceResult? DispatchEntryHold(Goal goal, GoalLifecycleState state, ConductorAutonomyPolicy policy) =>
        NeverStartedDispatchReconciliation.BeforeAdvance(_conductorTickKernel, goal, state, policy,
            reason => SoloAcceptanceFailure.Hold(goal, goal.Id.Value[..8], policy, reason),
            task => PreparedDispatchRecoveryEligibility.IsHeld(this, goal, task, _cohortWorkspace));
    internal PlannerEvidenceReadiness PlannerReadiness => _plannerEvidenceReadiness;
    private ConductorAdvanceResult AdvanceCore(Goal goal, ConductorAutonomyPolicy policy, string? runningHoldReason)
    {
        var goalId = goal.Id.Value;
        var goalPrefix = goalId[..8];
        ConductorTickStepLedger.MeasureWithinWalk("walk-hold-lifecycle-reconcile", () =>
        {
            _conflictIntegration?.ReconcileOpenRound(goal);
            FindingStagnationDecisionRecorder.ReconcileResets(_findingStagnationKernel ?? _conductorTickKernel, goal);
            _normalizeLifecycleState(goal,
                $"Conductor reconciled stale goal/task lifecycle state before lifecycle resolution for goal {goalPrefix}.");
        });
        var state = ConductorTickStepLedger.MeasureWithinWalk("walk-hold-lifecycle-facts", () => GoalLifecycle.ResolveState(goal, GetFacts(goal)));
        using var walkSteps = ConductorTickStepLedger.BeginWalkSteps("walk-hold-entry-holds");
        if (state is GoalLifecycleState.Merged or GoalLifecycleState.Recorded or GoalLifecycleState.CleanedUp &&
            !RecoverFlakeLandingCensus(goal))
            return MakeResult(goalId, goalPrefix, policy,
                AcceptanceFlakeLandingPolicy.HoldForCensusRecovery(state));
        if (goal.Status == GoalStatus.Parked)
            return MakeResult(goalId, goalPrefix, policy,
                new ConductorAdvanceOutcome.Held(state, "Goal is parked; explicit unpark is required before admission."));
        if (DispatchEntryHold(goal, state, policy) is { } startHold) return startHold;
        if (this.PlannerEntryHold(goal, state, policy) is { } plannerHold) return plannerHold;
        ConductorParkedWaitEscalationResolution.Resolve(_resolveParkedWaitEscalations, goal, state);
        if (state == GoalLifecycleState.CleanedUp)
            return MakeResult(goalId, goalPrefix, policy, new ConductorAdvanceOutcome.Done(state));
        if (this.EnvironmentEntryHold(goal, policy, state) is { } environmentHold) return environmentHold;
        if (SoloRepairTickObservation.IsSoloRepairState(state) && ReconcileSoloRepairOnPass(goal, goalPrefix, policy) is { } repairHold) return repairHold;
        if (AcceptanceAttributionPendingHandler.TryHoldRetained(goal, goalPrefix, policy, RecordEscalation) is { } pendingAttribution) return pendingAttribution;
        walkSteps?.MoveTo("walk-hold-lifecycle-entry");
        if (TryDecideLifecycleEntry(goal, goalPrefix, policy, state, out var lifecycleEntryResult, out var lifecycleEntryDecision))
            return lifecycleEntryResult;
        walkSteps?.MoveTo("walk-hold-recovery-routing");
        if (lifecycleEntryDecision.DiscriminatingEvidence == "failed-recovery")
            return ExecuteFailedGoalRecovery(goal, goalPrefix, policy, state);
        walkSteps?.MoveTo("walk-hold-deferred-no-change");
        if (TryRunDeferredNoChangeEvidence(goal, goalPrefix, policy, state, out var deferredNoChangeResult) ||
            TryRouteDeliveredFindingEvidenceToDeveloper(goal, goalPrefix, policy, state, out deferredNoChangeResult))
            return deferredNoChangeResult;
        walkSteps?.Dispose();
        // Classified policy holds own Verified re-admission; they do not route the recorded failure to workers.
        if (state == GoalLifecycleState.AcceptanceFailed &&
            (goal.LatestAcceptanceFailure?.SoloFailureReceipt is not null || goal.LatestAcceptanceFailure?.AttemptId is not null))
            return ConductorTickStepLedger.MeasureWithinWalk("walk-hold-recovery-routing",
                () => SoloAcceptanceFailure.Route(goal, goalPrefix, policy));
        return state switch
        {
            GoalLifecycleState.Verified when goal.LatestAcceptanceFailure is { IsEnvironmentalApparatus: true } || goal.LatestAcceptanceFailure is { FailedChecks.Count: > 0 } policyFailure && ConductorTickStepLedger.MeasureWithinWalk("walk-hold-recovery-routing", () => policyFailure.FailedChecks.All(IsOwnerReviewCheckName)) => ConductorTickStepLedger.MeasureWalkSubstep("hold-landing", () => ExecuteLanding(goal, goalPrefix, policy)),
            _ when goal.LatestAcceptanceFailure is not null &&
                ConductorTickStepLedger.MeasureWithinWalk("walk-hold-recovery-routing", () => SoloFreshGateAdmission.TryConsume(
                    _cohortKernel ?? _conductorTickKernel, goal, goalPrefix, policy, ReadCurrentCohortAttributionRevisions(goal), RecordEscalation)) is { } consumed => consumed,
            GoalLifecycleState.Created => ConductorTickStepLedger.MeasureWalkSubstep("hold-create-workspace", () => ExecuteCreateWorkspace(goal, goalPrefix, policy)),
            GoalLifecycleState.WorkspaceReady => ExecuteDispatchAndStart(goal, goalPrefix, policy, GoalLifecycleState.WorkspaceReady),
            GoalLifecycleState.Dispatched => ExecuteDispatchAndStart(goal, goalPrefix, policy, GoalLifecycleState.Dispatched),
            GoalLifecycleState.Running => ConductorTickStepLedger.MeasureWithinWalk("walk-running-hold-reason", () =>
                MakeResult(goalId, goalPrefix, policy, new ConductorAdvanceOutcome.Held(state, SandboxPreparationStartStatus.HoldReason(goal, runningHoldReason)) { WakeCondition = ConductorHeldVisitMemo.RunningWorkerWakeCondition(goal, runningHoldReason) })),
            GoalLifecycleState.AwaitingVerification => ConductorTickStepLedger.MeasureWithinWalk("walk-hold-entry-holds", () =>
                MakeResult(goalId, goalPrefix, policy, new ConductorAdvanceOutcome.Held(state, AwaitingVerificationHoldReasonBuilder.Build(goal)))),
            GoalLifecycleState.Verifying => ConductorTickStepLedger.MeasureWalkSubstep("hold-verifying", () => ExecuteVerifying(goal, goalPrefix, policy)),
            GoalLifecycleState.Verified => ConductorTickStepLedger.MeasureWalkSubstep("hold-landing", () => ExecuteLanding(goal, goalPrefix, policy)),
            GoalLifecycleState.Merged => ConductorTickStepLedger.MeasureWalkSubstep("hold-record-cleanup", () => ExecuteRecord(goal, goalPrefix, policy)),
            GoalLifecycleState.Recorded => ConductorTickStepLedger.MeasureWalkSubstep("hold-record-cleanup", () => ExecuteCleanup(goal, goalPrefix, policy)),
            GoalLifecycleState.AcceptanceFailed when ConductorTickStepLedger.MeasureWithinWalk("walk-hold-recovery-routing", () =>
                ReadCurrentCohortAttributionRevisions(goal) is { } current ? AttributedFailureDeveloperRoute.Decide(goal,
                    AttributedFailureDeveloperRoute.ReadAcceptanceFailure(goal.LatestAcceptanceFailure),
                    current.BranchRevision, current.MainRevision) : null) is { IsRoute: true } route => RouteAttributedFailure(goal, goalPrefix, policy, route),
            GoalLifecycleState.AcceptanceFailed when ConductorTickStepLedger.MeasureWithinWalk("walk-hold-recovery-routing",
                () => FaultRecordedAcceptanceFailureRoute.Decide(goal)) is { } faultRecorded =>
                ConductorTickStepLedger.MeasureWithinWalk("walk-hold-recovery-routing", () => ExecuteFaultRecordedAcceptanceFailure(goal, goalPrefix, policy, faultRecorded)),
            _ => ConductorTickStepLedger.MeasureWithinWalk("walk-hold-recovery-routing",
                () => Escalate(goal, goalPrefix, policy, state, $"Unhandled lifecycle state {state}"))
        };
    }
    private ConductorAdvanceResult RouteAttributedFailure(Goal goal, string goalPrefix, ConductorAutonomyPolicy policy, AttributedFailureRouteDecision route)
    {
        using var walkSteps = ConductorTickStepLedger.BeginWalkSteps("walk-hold-recovery-routing");
        route = FailureDiagnosis?.Enrich(goal, route) ?? route;
        if (AttributedFailureDiagnosisTarget.TryHold(goal, goalPrefix, policy, route, RecordEscalation) is { } held) return held;
        var failureRecordedAt = _utcNow();
        _retryTask(goal.Id, route.DeveloperTaskId!, route.Feedback!, null, RetryCause.NewTestFinding);
        var retryGoal = GetCurrentGoal(goal);
        var retryTask = retryGoal.FindTask(route.DeveloperTaskId!);
        OperatorRoutingNoteLedger.OpenHold(retryTask, failureRecordedAt,
            policy.AutomaticRetryOperatorRoutingHoldSeconds, null, [route.Feedback!]);
        if (policy.AutomaticRetryOperatorRoutingHoldSeconds > 0)
            _recordTaskNote(goal.Id, retryTask.Id, AcceptanceRetryRoutingHoldGate.Describe(retryTask, _utcNow()));
        walkSteps?.Dispose();
        return ExecuteDispatchAndStart(retryGoal, goalPrefix, policy, GoalLifecycleState.WorkspaceReady);
    }
    internal GoalLifecycleFacts GetFacts(Goal goal) => RepositoryTupleLanding?.ProjectFacts(goal, _getFacts(goal)) ?? _getFacts(goal);
    private static string FormatFocusedEvidenceResult(FocusedEvidenceRunResult evidence) =>
        FocusedEvidenceResultText.Format(evidence, TrimForConductorMessage);

    private static string BuildTerminalEscalationReason(Goal goal, GoalLifecycleState state) =>
        ConductorOutcomeText.BuildTerminalEscalationReason(goal, state, TrimForConductorMessage);

    private static string TrimForConductorMessage(string value)
    {
        var normalized = Regex.Replace(value.Trim(), @"\s+", " ");
        const int maxLength = 800;
        return normalized.Length <= maxLength
            ? normalized
            : normalized[..maxLength] + "...";
    }

    private ConductorAdvanceResult ExecuteDispatchAndStart(
        Goal goal,
        string goalPrefix,
        ConductorAutonomyPolicy policy,
        GoalLifecycleState fromState)
    {
        using var walkSteps = ConductorTickStepLedger.BeginWalkSteps("walk-dispatch-admission-holds");
        goal = GetCurrentGoal(goal);
        if (AcceptanceRetryRoutingHoldGate.Check(goal, _utcNow(), fromState) is { } routingHold)
            return MakeResult(goal.Id.Value, goalPrefix, policy, routingHold);
        var running = _getRunningPaidWorkerCount();
        var workerAdmission = GetWorkerAdmissionSnapshot(policy);
        var workerCap = workerAdmission.EffectiveWorkerCap;
        var facts = new DispatchAdmissionFacts(running, workerAdmission.ConfiguredWorkerCap,
            workerAdmission.AdmissionCapacity, workerAdmission.ReservedGateSlots, workerCap, policy.MaxConcurrentPaidWorkers);
        var decision = DispatchAdmissionPolicy.Evaluate(facts);

        if (decision.Action == DispatchAdmissionAction.Hold)
        {
            var admissionClamped = workerCap < workerAdmission.ConfiguredWorkerCap;
            if (admissionClamped)
            {
                var reason = decision.DiscriminatingEvidence;
                Console.WriteLine(
                    $"ADMISSION goal={goalPrefix} result=deferred reason={reason} cap={workerCap} running={running} " +
                    $"configuredCap={workerAdmission.ConfiguredWorkerCap} admissionCapacity={workerAdmission.AdmissionCapacity}");
            }

            EmitPhaseTiming("dispatch-prep", goal, TimeSpan.Zero, $"tasks={CountAssignedTasks(goal)} result=held-cap running={running}");
            return MakeResult(goal.Id.Value, goalPrefix, policy,
                new ConductorAdvanceOutcome.Held(fromState, decision.Reason) { Decision = decision.ToRecord(), Owner = ConductorHoldOwner.WorkerCapacity });
        }

        if (SliceBatchAdmissionEvaluator?.Evaluate(goal) is { } sliceDecision)
        {
            decision = DispatchAdmissionPolicy.Evaluate(facts with
                { SliceBatchAdmissionAllowed = sliceDecision.IsAllowed, SliceBatchAdmissionReason = sliceDecision.Reason });
            if (decision.Action == DispatchAdmissionAction.Hold)
                return MakeResult(goal.Id.Value, goalPrefix, policy,
                    new ConductorAdvanceOutcome.Held(fromState, decision.Reason) { Decision = decision.ToRecord() });
        }

        goal = ExitedDispatchReconciliationExecutor.Execute(goal, _reconcileExitedDispatch, GetCurrentGoal);

        var unreconciledTask = goal.Tasks.FirstOrDefault(task =>
            task.LastProcess is { } process &&
            DispatchProcessCompletionState.IsExitedWithoutAppliedCompletion(task, process));
        var startFacts = new DispatchStartFacts(goal.Id.Value);
        if (unreconciledTask is not null)
        {
            var startDecision = DispatchStartPolicy.Evaluate(startFacts with
                { UnreconciledTaskIdPrefix = unreconciledTask.Id.Value[..8] });
            _recordTaskNote(goal.Id, unreconciledTask.Id, startDecision.Reason);
            return MakeResult(goal.Id.Value, goalPrefix, policy,
                new ConductorAdvanceOutcome.Held(fromState, startDecision.Reason) { Decision = startDecision.ToRecord() });
        }

        walkSteps?.MoveTo("walk-dispatch-workspace-integration");
        if (!ConductorMissingWorktreeRecovery.TryPrepareForDispatch(
            goal, _prepareMissingWorkspace, startFacts, out var workspaceOwnership, out var preparationFailure))
            return DispatchStartResult(goal, goalPrefix, policy, fromState, preparationFailure);
        using var retainedWorkspaceOwnership = workspaceOwnership;
        if (EnvironmentGate?.Check(goal, policy, fromState) is { } environmentHold) return environmentHold;
        DeveloperBranchIntegrationResult? developerIntegration = null;
        if (fromState == GoalLifecycleState.WorkspaceReady &&
            HasAssignedDeveloperReadyForDispatch(goal))
        {
            var operationStart = workspaceOwnership is null ? _tryBeginDeveloperIntegrationEvidenceOperation?.Invoke(goal) : null;
            using var operationScope = operationStart?.Scope;
            using var integrationEvidenceMutationLease = operationStart is null && workspaceOwnership is null
                ? _tryAcquireEvidenceMutationLease(goal, "conductor:developer-branch-integration")
                : null;
            var integrationExecution = DeveloperDispatchIntegrationExecutor.Execute(
                goal,
                operationStart,
                integrationEvidenceMutationLease ?? workspaceOwnership,
                _integrateMainBeforeDeveloperDispatch,
                _recordPreDispatchIntegrationReceipt);
            startFacts = PostIntegrationFindingRerun.ApplyIntegrationFacts(startFacts, integrationExecution);
            if (integrationExecution.RefusalKind != DeveloperDispatchIntegrationRefusalKind.None)
                return DispatchStartResult(goal, goalPrefix, policy, fromState, startFacts);
            developerIntegration = integrationExecution.Integration;
        }

        if (developerIntegration is not null && (_cohortKernel ?? _conductorTickKernel) is { } kernel)
        {
            var rerun = PostIntegrationFindingRerun.ReconcilePostIntegrationFindings(this, kernel, goal, developerIntegration,
                policy, fromState, ResolveFindingEvidenceRequiredTestClasses, CaptureReceiptVerifierIdentity);
            if (rerun is not null) return MakeResult(goal.Id.Value, goalPrefix, policy, rerun);
            goal = GetCurrentGoal(goal);
        }

        if (fromState == GoalLifecycleState.WorkspaceReady &&
            TryIntegrateMainBeforeReadOnlyDispatch(goal, goalPrefix, policy, fromState, out var readOnlyIntegrationHold, workspaceOwnership))
            return readOnlyIntegrationHold;
        if (TryHoldForMainDrift(goal, goalPrefix, policy, fromState, startFacts, out var mainDriftHold))
            return mainDriftHold;

        walkSteps?.MoveTo("walk-dispatch-candidate-holds");
        if (TryRunDeveloperCompletionStructuralPreflight(goal, goalPrefix, policy, fromState, out var dispatchHold) ||
            TryRefuseUnchangedCandidateDispatch(goal, goalPrefix, policy, fromState, out dispatchHold) ||
            TryRunPreReviewEvidenceStage(goal, goalPrefix, policy, fromState, out dispatchHold))
            return dispatchHold;
        walkSteps?.Dispose();

        var currentGoal = goal;
        var execution = ConductorTickStepLedger.MeasureWalkSubstep("hold-dispatch-start", () => DispatchStartExecutor.Execute(
            goal, goalPrefix, policy, fromState,
            (g, p) => ConductorTickStepLedger.MeasureWalkSubstep("dispatch-start-dispatch-and-start", () => _dispatchWithWorkspaceOwnership is { } dispatch ? dispatch(g, p, workspaceOwnership) : _dispatchAndStart(g, p)),
            (g, p) => ConductorTickStepLedger.MeasureWalkSubstep("dispatch-start-start-recorded", () => _startWithWorkspaceOwnership is { } start ? start(g, p, workspaceOwnership) : _startRecordedDispatches(g, p)),
            action => ConductorTickStepLedger.MeasureWalkSubstep("dispatch-start-recover-sandbox-prep", () => _recoverSandboxPrep(action)), () => ConductorTickStepLedger.MeasureWalkSubstep("dispatch-start-remediation", RunDispatchRemediation), () => ConductorTickStepLedger.MeasureWalkSubstep("dispatch-start-read-goal", () => currentGoal = GetCurrentGoal(currentGoal)),
            timing =>
            {
                if (timing.Phase == DispatchStartExecutor.PrepPhase)
                    EmitPhaseTiming(timing.Phase, timing.Goal, timing.Outcome!, timing.Elapsed, timing.Detail);
                else
                    EmitGoalPhaseTiming(timing.Phase, timing.Goal, timing.Elapsed, timing.Detail);
            }));
        workspaceOwnership?.Complete("Ordinary dispatch preparation returned; its independent outcome remains authoritative.");
        goal = GetCurrentGoal(currentGoal);
        if (execution.RecoveryFailureReason is { } recoveryFailure)
            return Escalate(goal, goalPrefix, policy, fromState, recoveryFailure);
        var outcome = execution.Outcome;

        startFacts = startFacts with { StartOutcomeCategory = outcome.Category.ToString(), StartOutcomeReason = outcome.Reason ?? "" };
        if (outcome.Category == DispatchStartOutcomeCategory.Deferred)
        {
            var deferred = DispatchStartResult(goal, goalPrefix, policy, fromState, startFacts);
            return deferred with { Outcome = ((ConductorAdvanceOutcome.Held)deferred.Outcome) with { Owner = outcome.HoldOwner } };
        }
        if (outcome.Category == DispatchStartOutcomeCategory.Started)
        {
            var startedDecision = DispatchStartPolicy.Evaluate(startFacts);
            if (startedDecision.Action != DispatchStartAction.Proceed)
                throw new InvalidOperationException($"Dispatch start decision for goal {goalPrefix} was {startedDecision.Action}, expected Proceed for a started dispatch.");
            SliceBatchAdmissionEvaluator?.RecordAdmitted(goal);
            return MakeResult(goal.Id.Value, goalPrefix, policy,
                new ConductorAdvanceOutcome.Executed(fromState, "Subscription dispatch started") { Decision = startedDecision.ToRecord() });
        }

        // When all ready tasks are blocked or deferred, hold rather than escalate so the conductor
        // retries on the next tick. Uses the canonical DispatchReadinessEvaluator so this decision
        // always agrees with GoalReadinessPreflight and CrossGoalSubscriptionStartPlanner.
        if (outcome.Category == DispatchStartOutcomeCategory.EmptyBatch)
        {
            var readiness = _evaluateReadiness(goal);
            startFacts = WithReadinessFacts(startFacts, readiness);
            if (readiness is DispatchReadinessDeferred)
            {
                return DispatchStartResult(goal, goalPrefix, policy, fromState, startFacts);
            }

            if (TryDescribeCancelledPredecessorBlocker(goal, out var terminalBlocker))
            {
                return DispatchStartResult(goal, goalPrefix, policy, fromState,
                    startFacts with { CancelledPredecessorBlocker = terminalBlocker });
            }

            if (TryDescribeCancelledReviewerBlocker(goal, out var reviewerBlocker))
                return DispatchStartResult(goal, goalPrefix, policy, fromState,
                    startFacts with { CancelledPredecessorBlocker = reviewerBlocker });

            if (readiness is not DispatchReadinessBlocked { HasCandidates: false })
            {
                return DispatchStartResult(goal, goalPrefix, policy, fromState, startFacts with
                    { AssignedTasksBlockedReason = FormatAssignedTasksBlockedReason(goal, readiness, outcome.Reason) });
            }
        }

        return DispatchStartResult(goal, goalPrefix, policy, fromState, startFacts);
    }
}

internal sealed record LandingEscalationRecheckResult(
    bool ConditionResolved,
    string Status,
    string Observation,
    string EvidenceFingerprint,
    bool TerminalUnsatisfiable = false);

internal sealed record ConductorLandingReceipt(
    string GoalId,
    IReadOnlyList<string> ChangedFiles,
    string? LandingSha = null, string? GateAttemptId = null, string? GateLanePlanPath = null, string? PreviousMainSha = null);
