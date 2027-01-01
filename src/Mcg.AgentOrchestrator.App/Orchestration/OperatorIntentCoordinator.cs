using System.Text.Json;
using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record OperatorIntentExecutionResult(
    bool MutatedGoalState,
    IReadOnlyList<string> ProgressLines)
{
    public bool RejectedAdjudication { get; init; }
    public bool PreserveGoalHold { get; init; }
    public bool OnlyDismissedHumanInput { get; init; }
}

internal sealed partial class OperatorIntentCoordinator
{
    internal const string ClaimOwner = "conduct-loop";
    internal const int MaxIntentsPerGoalPerTick = 32;
    internal const string TerminalGoalEvictedReasonCode = "goal-terminal-evicted";

    private readonly IOperatorIntentStore _store;
    private readonly string? _orchestratorDirectory;
    internal OperatorGateCancellation? GateCancellation { get; init; }
    internal OperatorIntentAttributionResolutionApplier? AttributionResolution { get; init; }
    internal MultiRepositoryLandingRepair? LandingRepair { get; init; }
    internal CohortMemberReopenedGateAbandonment? ReopenedMemberGateAbandonment { get; init; }
    internal Func<Goal, GoalLifecycleState>? ResolveLifecycleState { get; init; }
    internal Func<GoalId, GoalPromotionFact?>? ReadPromotionFact { get; init; }
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly int _ticksExaminedLimit;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, HashSet<string>> _tickExaminations = new();
    private readonly Func<GoalId, string?>? _goalHeadResolver;
    private readonly Func<Goal, (string ExecutionDirectory, string IntegrationBranch)?>? _rebindCarryContext;
    private readonly Func<GoalId, string, string?>? _policyChangeFingerprintResolver;
    private readonly OperatorIntentAdjudication? _adjudication;
    private readonly ICollaborationItemStore? _decisions;
    private readonly ClarificationAnswerResolver? _clarificationAnswers;
    private readonly ClarificationAnswerRecovery? _clarificationAnswerRecovery;
    private readonly Dictionary<string, List<(string IntentId, string Outcome)>> _pendingCompletions =
        new(StringComparer.Ordinal);

    private enum RetryClarificationHandling
    {
        NotRequired,
        AwaitingExistingAnswer,
        AwaitingNewAnswer,
        AwaitingOtherHumanInput,
        Resumed
    }

    public OperatorIntentCoordinator(
        IOperatorIntentStore store,
        Func<DateTimeOffset>? utcNow = null,
        Func<GoalId, string?>? goalHeadResolver = null,
        ICollaborationItemStore? decisions = null,
        Func<GoalId, long?>? goalStateVersionResolver = null,
        AdjudicationEvidenceResolver? evidenceResolver = null,
        Func<GoalId, string, string?>? policyChangeFingerprintResolver = null,
        ClarificationAnswerResolver? clarificationAnswers = null,
        ClarificationAnswerRecovery? clarificationAnswerRecovery = null,
        AcceptanceFailingTestIndex? apparatusRegateIndex = null,
        int apparatusRegateCap = ApparatusRedGate.DefaultPerGoalRegateCap,
        Func<GoalId, bool>? hasLiveAcceptanceAttempt = null,
        Func<Goal, PassedGateHold?>? passedGateHold = null,
        Func<Goal, PassedGateHold, string, bool>? requestPassedGateRegate = null,
        string? orchestratorDirectory = null,
        int ticksExaminedLimit = TaskIntentAdmissionLimits.DefaultTicksExaminedLimit,
        string? executionDirectory = null,
        Func<Goal, (string ExecutionDirectory, string IntegrationBranch)?>? rebindCarryContext = null,
        Func<Goal, ConductorParallelAcceptanceAttempt?>? failedPreReviewHold = null,
        Func<Goal, ConductorParallelAcceptanceAttempt, bool>? requestFailedPreReviewRegate = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ticksExaminedLimit);
        _ticksExaminedLimit = ticksExaminedLimit;
        _store = store;
        _rebindCarryContext = rebindCarryContext;
        _orchestratorDirectory = orchestratorDirectory;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _goalHeadResolver = goalHeadResolver;
        _policyChangeFingerprintResolver = policyChangeFingerprintResolver;
        _decisions = decisions;
        _clarificationAnswers = clarificationAnswers;
        _clarificationAnswerRecovery = clarificationAnswerRecovery;
        if ((decisions is null) != (goalStateVersionResolver is null))
            throw new ArgumentException("Adjudication requires both a decision store and a goal-state-version resolver.");
        _adjudication = decisions is null ? null : new OperatorIntentAdjudication(
            decisions, goalStateVersionResolver!, evidenceResolver ?? new AdjudicationEvidenceResolver(),
            goalHeadResolver, apparatusRegateIndex, apparatusRegateCap, hasLiveAcceptanceAttempt,
            passedGateHold, requestPassedGateRegate, executionDirectory,
            failedPreReviewHold, requestFailedPreReviewRegate, orchestratorDirectory,
            executionDirectory is null ? null : kernel =>
                new FailedRoundCheckpointPreDispatch(kernel, executionDirectory, TrunkBranchName.Default));
    }

    private static Func<string, CancellationToken, Task<long?>> BuildGoalStateVersionReader(string stateDirectory)
    {
        var stateDbPath = Path.Combine(stateDirectory, "state.db");
        return (goalId, cancellationToken) =>
            SqliteOrchestratorStateRepository.TryLoadGoalStateVersionAsync(stateDbPath, goalId, cancellationToken);
    }

    public static OperatorIntentCoordinator CreateDefault(OrchestratorWorkspace workspace,
        GoalCreationOperatorIntentHandler? goalCreation = null)
    {
        var versionReader = BuildGoalStateVersionReader(workspace.OrchestratorDirectory);
        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var solo = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts"), workspace.IntegrationBranch, workspace.ExecutionDirectory);
        var grouped = OwnedChildAttemptCoordinatorFactory.CreateGroupedGate(workspace, null);
        var preReview = OwnedChildAttemptCoordinatorFactory.CreateFocusedEvidence(workspace, null);
        var events = new ConductEventLogWriter(workspace.ConductEventsLogPath);
        var executorsPath = RemoteLaneExecutorConfiguration.ResolveStorePath(workspace.ExecutionDirectory);
        var executorSettings = new ExecutorSettingIntentHandler(executorsPath, workspace.ConductEventsLogPath,
            new RemoteExecutorSlotsFileSync(GoalAcceptanceVerifier.RunRemoteLaneTransportAsync,
                workspace.ExecutionDirectory, TimeSpan.FromSeconds(30)));
        var refinement = new GoalRefinementService(
            new InMemoryModelProviderRegistry([]), ModelFunctionCatalog.Empty, collaboration,
            new SpecRefinerPrecedentStore(workspace.SpecRefinerPrecedentsPath));
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        return new(
            SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory),
            orchestratorDirectory: workspace.OrchestratorDirectory,
            executionDirectory: workspace.ExecutionDirectory,
            rebindCarryContext: _ => (workspace.ExecutionDirectory, workspace.IntegrationBranch),
            goalHeadResolver: goalId => ResolveGoalHead(workspace.ExecutionDirectory, goalId),
            decisions: collaboration,
            goalStateVersionResolver: goalId => versionReader(goalId.Value, CancellationToken.None).GetAwaiter().GetResult(),
            evidenceResolver: new AdjudicationEvidenceResolver(workspace.OrchestratorDirectory),
            apparatusRegateIndex: ConductorStewardCaseDSources.CreateIndex(workspace),
            hasLiveAcceptanceAttempt: BuildLiveAcceptanceAttemptQuery(solo),
            failedPreReviewHold: goal => preReview.TryReadLatest(goal.Id.Value),
            requestFailedPreReviewRegate: (goal, attempt) => preReview.TryRequestFailedPreReviewRegate(
                goal, attempt.AttemptId, attempt.BranchHeadSha!, () => ResolveGoalHead(workspace.ExecutionDirectory, goal.Id)),
            passedGateHold: goal => PassedGateRegateAdmission.Resolve(goal, solo.TryReadLatest(goal.Id.Value),
                ResolveGoalHead(workspace.ExecutionDirectory, goal.Id)),
            requestPassedGateRegate: (goal, hold, detail) =>
            {
                if (!solo.TryInvalidatePassedReceipt(goal, hold.AttemptId, hold.Candidate,
                    ConductorEvidenceSupersessionCause.OperatorRegate, detail,
                    () => ResolveGoalHead(workspace.ExecutionDirectory, goal.Id))) return false;
                GoalOperationJournal.Completed(workspace.ExecutionDirectory, goal, "operator:passed-gate-regate", detail);
                return true;
            },
            clarificationAnswers: (key, answer, briefVersion) =>
                refinement.TryResolveOpenClarificationAsync(key, answer, briefVersion),
            clarificationAnswerRecovery: (key, answer, briefVersion) =>
                refinement.TryRecoverResolvedClarificationPrecedentAsync(key, answer, briefVersion),
            policyChangeFingerprintResolver: (goalId, sha) =>
            {
                try
                {
                    var path = GoalWorktrees.TryResolve(workspace.ExecutionDirectory, goalId);
                    return path is null ? null : AcceptanceOwnerProtectedFingerprint.ComputeForCandidate(path, sha, workspace.IntegrationBranch);
                }
                catch
                {
                    return null;
                }
            })
        {
            GoalCreation = goalCreation,
            RevertedLandingRefile = goalCreation is null ? null : new(workspace, new BoardFillCliGoalIntake(workspace, goalCreation)),
            ScopeGrantCheckout = goal => workspace.ResolveExecutionDirectory(goal.Id),
            IntegrationScopeOwner = kernel => new ConductorConflictIntegration(kernel, workspace.ExecutionDirectory,
                workspace.IntegrationBranch, (g, t, n, k, c) => throw new InvalidOperationException("Intent application cannot retry integration."),
                _ => throw new InvalidOperationException("Intent application cannot dispatch integration."), statePath: workspace.SqliteStatePath),
            GateCancellation = new(solo, grouped, events),
            MainFix = new([solo, preReview], grouped, workspace),
            AttributionResolution = new(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName),
                goal => ConductorGitRevisionReader.TryReadGoalPair(workspace.ExecutionDirectory, workspace.IntegrationBranch, goal.Id)),
            LandingRepair = new(workspace, OrchestratorProjectRegistry.CreateDefault()),
            ReopenedMemberGateAbandonment = new(grouped, events),
            ReadPromotionFact = goalId => repository.ReadPromotionFactAsync(goalId).GetAwaiter().GetResult(),
            ResolveLifecycleState = goal => GoalLifecycle.ResolveState(goal,
                GoalLifecycleFactsReader.Read(workspace, goal, rejectMalformedJournalEntries: true)),
            CancelLatestProcess = (kernel, goalId, taskId) =>
                OperatorCancelAwareDispatchRunner.ForWorkspace(workspace).CancelLatestProcess(kernel, goalId, taskId),
            CancelCompletionBuild = (kernel, goalId, taskId, target) =>
                OperatorCancelAwareDispatchRunner.ForWorkspace(workspace).CancelCompletionBuildEvidence(kernel, goalId, taskId, target),
            Lessons = new OperatorLessonIntentServices(
                new SqliteOperatorLessonStore(workspace.OperatorLessonsStorePath),
                new AdjudicationEvidenceResolver(workspace.OrchestratorDirectory),
                goalId =>
                {
                    if (!File.Exists(workspace.SqliteStatePath)) return null;
                    var loaded = SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
                        .LoadGoalsAsync([new GoalId(goalId)]).GetAwaiter().GetResult();
                    return loaded.Goals.FirstOrDefault();
                },
                prefix => !File.Exists(workspace.SqliteStatePath) ? [] :
                    SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
                        .ListGoalIdStatusesAsync().GetAwaiter().GetResult()
                        .Where(goal => goal.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        .Select(goal => goal.Id).ToArray(),
                BuildLessonLandedPredicate(workspace.ExecutionDirectory)),
            Escapes = new OperatorEscapeIntentServices(
                new SqliteOperatorEscapeStore(workspace.OperatorEscapesStorePath),
                () => File.Exists(workspace.SqliteStatePath)
                    ? SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
                        .ListGoalIdStatusesAsync().GetAwaiter().GetResult().Select(g => g.Id).ToArray()
                    : [],
                id => HasGoalLandedEvent(workspace.GoalLifecycleEventsDirectory, id)),
            ExperimentFlags = new ExperimentFlagIntentHandler(workspace.ExperimentStorePath,
                Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json"),
                RemoteLaneExecutorConfiguration.ResolveStorePath(workspace.ExecutionDirectory)),
            ExperimentDecisions = new ExperimentDecideIntentHandler(workspace.ExperimentStorePath,
                () => SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory)),
            EpicOutcomes = new EpicOutcomeIntentHandler(workspace.PortfolioStorePath),
            Directives = new OperatorDirectiveIntentHandler(workspace.OperatorDirectivesStorePath),
            ProviderResets = new ProviderResetRetainedSourceRecorder(() => new SqliteOrchestratorStateRepository(workspace.SqliteStatePath)),
            ClaudeUsageBackfills = new ClaudeUsageBackfillIntentHandler(() => new SqliteOrchestratorStateRepository(workspace.SqliteStatePath)),
            DriverUsage = new DriverUsageIntentHandler(new(workspace.DriverUsageStorePath),
                sessions => DriverUsageIntentHandler.FindWorkers(workspace.SqliteStatePath, sessions)),
            ExecutorSettings = executorSettings,
            SlotController = new ExecutorSlotController(
                AcceptancePartitionVerdictCache.ResolveHostStateRoot(workspace.ExecutionDirectory), executorsPath,
                executorSettings, events, () => ExecutorSlotSampleReader.ReadSettings(
                    Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json")))
        };
    }

    internal static Func<GoalId, bool> BuildLiveAcceptanceAttemptQuery(
        ConductorParallelAcceptanceAttemptCoordinator attempts) =>
        goalId => attempts.GetCapacityReservingAttempts([goalId.Value]).Count > 0;

    public IReadOnlyList<string> ListActionableGoalIds() =>
        _store.ListActionableGoalIdsAsync().GetAwaiter().GetResult();

    internal bool HasRelaunchBlockingIntents() =>
        _pendingCompletions.Count > 0 || ListActionableGoalIds().Count > 0 ||
        _store.ListActionableSummariesAsync([OperatorIntentScopes.Workspace]).GetAwaiter().GetResult().Count > 0;

    public IReadOnlyList<OperatorIntentRecord> CaptureGoalBatch()
    {
        if (_store is SqliteOperatorIntentStore sqlite)
            sqlite.ReplaySuppressionWithdrawals();
        return _store.CaptureGoalBatchAsync(ClaimOwner).GetAwaiter().GetResult();
    }

    internal bool HasPendingCompletion(string goalId) =>
        _pendingCompletions.TryGetValue(goalId, out var pending) && pending.Count > 0;

    public OperatorIntentExecutionResult ExecutePending(
        AgentOrchestratorKernel kernel, Goal goal, IReadOnlySet<string>? intentIds = null,
        IReadOnlySet<string>? retryAnswerIds = null)
    {
        if (_pendingCompletions.TryGetValue(goal.Id.Value, out var uncommitted) && uncommitted.Count > 0)
        {
            // A rejected checkpoint can rebase the kernel onto stored state without our marker.
            // Resume the existing claim/expiry protocol; an in-memory completion is not authority.
            var preserveGoalHold = false;
            var onlyDismissedHumanInput = true;
            uncommitted.RemoveAll(completion =>
            {
                OperatorIntentRecord? stored;
                try
                {
                    stored = _store.GetAsync(completion.IntentId).GetAwaiter().GetResult();
                }
                catch
                {
                    // An unreadable verb cannot prove that a repair is safe to release or resume.
                    preserveGoalHold = true;
                    onlyDismissedHumanInput = false;
                    return false;
                }

                onlyDismissedHumanInput &= stored?.Verb == OperatorIntentVerbs.HumanInputDismiss;
                if (stored is not null && (stored.Verb == OperatorIntentVerbs.CriterionEvidenceSupersede ||
                    stored.Verb == OperatorIntentVerbs.HumanInputDismiss ||
                    ShouldPreserveRecoveryHold(goal.CurrentHold, stored)))
                    preserveGoalHold = true;

                if (stored?.Verb != OperatorIntentVerbs.TaskGraphRepair)
                    return false;
                if (!goal.Timeline.Any(item => item.OperatorIntentApplied?.IntentId == completion.IntentId))
                    return true;
                preserveGoalHold = true;
                return false;
            });
            if (uncommitted.Count == 0)
                _pendingCompletions.Remove(goal.Id.Value);
            else
                return new OperatorIntentExecutionResult(
                    MutatedGoalState: true,
                    [$"OPERATOR_INTENT goal={goal.Id.Value[..8]} result=waiting-for-state-commit count={uncommitted.Count}"])
                    { PreserveGoalHold = preserveGoalHold, OnlyDismissedHumanInput = onlyDismissedHumanInput };
        }

        var mutated = false;
        var preserveHold = false;
        var rejectedAdjudication = false;
        var lines = new List<string>();
        var appliedVerbs = new List<string>();
        var tickIdentity = ConductorTickStepLedger.CurrentTickIdentity;
        var examinedThisTick = tickIdentity is null ? null : _tickExaminations.GetOrCreateValue(tickIdentity);
        (string IntentId, string Note, (string Status, string? Attempt)? Snapshot)? pendingWait = null;
        OperatorIntentRecord? unapplied = null;
        for (var count = 0; count < MaxIntentsPerGoalPerTick; count++)
        {
            var intent = (intentIds is not null
                ? _store.ClaimNextInBatchAsync(goal.Id.Value, ClaimOwner, intentIds, pendingOnly: appliedVerbs.Count > 0)
                : appliedVerbs.Count == 0
                ? _store.ClaimNextAsync(goal.Id.Value, ClaimOwner)
                : _store.ClaimNextPendingAsync(goal.Id.Value, ClaimOwner)).GetAwaiter().GetResult();
            if (intent is null)
            {
                break;
            }

            var marker = BuildApplicationMarker(intent);
            var typedApplied = !string.IsNullOrEmpty(intent.Id) &&
                goal.Timeline.Any(item => item.OperatorIntentApplied is { } applied &&
                    applied.IntentId == intent.Id && applied.Outcome != "rejected");
            var legacyApplied = !typedApplied && goal.Timeline.Any(item =>
                item.OperatorIntentApplied is null &&
                item.Message.Contains(marker, StringComparison.Ordinal));
            if ((typedApplied || legacyApplied) && intent.Verb != OperatorIntentVerbs.IntegrationScope)
            {
                var recordedBlocker = goal.Timeline.LastOrDefault(item =>
                    item.OperatorIntentApplied is { BlockedBy: not null } applied &&
                    applied.IntentId == intent.Id)?.OperatorIntentApplied?.BlockedBy;
                var recoveredOutcome = recordedBlocker is not null
                    ? $"AppliedBlocked; recovered durable operator-intent payload {intent.Id}; {OperatorIntentEffectCheck.Describe(recordedBlocker)}"
                    : typedApplied
                    ? $"Applied; recovered durable operator-intent payload {intent.Id}."
                    : $"Applied; recovered durable goal marker {marker}.";
                recoveredOutcome += OperatorRouteNoteAdmission.Outcome(goal, intent.TaskId, intent.Id);
                recoveredOutcome += AnswerOutcome(goal, intent);
                if (intent.Verb == OperatorIntentVerbs.AttributionResolve &&
                    AttributionResolution?.RecoverRetirementDetail(goal.Id, intent.Id) is { } recoveredDetail)
                    recoveredOutcome += " " + recoveredDetail;
                _store.CompleteAsync(
                    intent.Id,
                    ClaimOwner,
                    OperatorIntentStatus.Applied,
                    recoveredOutcome,
                    _utcNow()).GetAwaiter().GetResult();
                lines.Add($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} goal={goal.Id.Value[..8]} result=applied-recovered");
                continue;
            }

            // Reconcile persisted effects before expiry: a crash after goal persistence is Applied,
            // even when its original admission deadline has passed. Only this goal-state owner expires
            // requests; dispatch never drops protection while an applier could still mutate the goal.
            var taskSnapshot = ReadTaskSnapshot(goal, intent);
            var now = _utcNow();
            if (EvaluateAdmissionBound(kernel, goal, intent, taskSnapshot, examinedThisTick, now) is { } bound)
            {
                var token = bound.Token();
                _store.CompleteAsync(intent.Id, ClaimOwner, OperatorIntentStatus.Rejected,
                    $"Rejected: task-intent-admission-expired bound={token}.", now).GetAwaiter().GetResult();
                if (_decisions is not null)
                    TaskIntentAdmissionExpiredAttention.Raise(_decisions, goal, intent, bound);
                lines.Add($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} goal={goal.Id.Value[..8]} result=rejected reason=task-intent-admission-expired bound={token}");
                continue;
            }

            if (intent.AdmissionExpiresAt.HasValue && intent.SubmittedTaskStatus is null &&
                taskSnapshot is { } snapshot && _store is SqliteOperatorIntentStore sqliteStore)
                sqliteStore.CaptureMissingSubmissionSnapshotAsync(intent.Id, ClaimOwner, snapshot).GetAwaiter().GetResult();

            if (!OperatorIntentBatchPolicy.CanJoinPass(appliedVerbs, intent))
            {
                // Keep the claim for the next tick, after this batch is durable.
                unapplied = intent;
                break;
            }

            try
            {
                GoalLifecycleState? lifecycleState = null;
                if (intent.Verb == OperatorIntentVerbs.CriterionEvidenceSupersede && goal.Status == GoalStatus.Verified)
                {
                    var request = Deserialize<CriterionEvidenceSupersedeOperatorIntentPayload>(intent);
                    var obligation = goal.CriterionEvidenceObligations.FirstOrDefault(item => item.Id == request.ObligationId)
                        ?? throw new KeyNotFoundException($"Criterion evidence obligation '{request.ObligationId}' was not found.");
                    CriterionEvidenceSupersession.ValidateRequest(obligation, intent.Actor, request.Reason);
                    try { lifecycleState = ResolveLifecycleState?.Invoke(goal); }
                    catch (Exception ex)
                    {
                        // Keep the claim retryable when only the lifecycle rule is unresolved.
                        lines.Add($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} goal={goal.Id.Value[..8]} result=retryable reason=lifecycle-read-failed detail={Sanitize(ex.Message)}");
                        unapplied = intent;
                        break;
                    }
                }

                ValidateCompletedDutyIntent(goal, intent);
                var retryClarification = HandleRetryClarification(kernel, goal, intent, out var blockers);
                if (retryClarification is RetryClarificationHandling.AwaitingExistingAnswer or
                    RetryClarificationHandling.AwaitingNewAnswer or RetryClarificationHandling.AwaitingOtherHumanInput)
                {
                    var answered = TryApplyQueuedAnswer(kernel, goal, lines, out var answerMutated, retryAnswerIds ?? intentIds);
                    var afterWait = ReadTaskSnapshot(kernel.GetGoal(goal.Id), intent);
                    pendingWait = (intent.Id, BuildRetryWaitNote(retryClarification, blockers),
                        afterWait != taskSnapshot ? afterWait : null);
                    unapplied = intent;
                    if (answered)
                    {
                        mutated |= answerMutated || retryClarification == RetryClarificationHandling.AwaitingNewAnswer;
                        break;
                    }
                    lines.Add($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} goal={goal.Id.Value[..8]} result=" +
                        (retryClarification == RetryClarificationHandling.AwaitingOtherHumanInput
                            ? "awaiting-task-human-input"
                            : "awaiting-retry-cause"));
                    mutated |= retryClarification == RetryClarificationHandling.AwaitingNewAnswer;
                    break;
                }

                string? attributionRetirement = null;
                AgentRole? routeNextRole = null;
                if (retryClarification != RetryClarificationHandling.Resumed)
                {
                    Apply(kernel, goal, intent, () => mutated = true, lifecycleState, out attributionRetirement, out routeNextRole);
                }
                kernel.RecordOperatorIntentApplied(
                    goal.Id,
                    intent.Id,
                    intent.Verb,
                    intent.TaskId,
                    intent.Actor,
                    intent.Channel,
                    intent.AuthenticationAssurance,
                    $"{marker} verb={intent.Verb} task={intent.TaskId ?? "none"} actor={intent.Actor} channel={intent.Channel} auth={intent.AuthenticationAssurance}",
                    intent.ActorKind,
                    outcome: "applied",
                    retryRoundKind: intent.Verb == OperatorIntentVerbs.Retry
                        ? Deserialize<RetryOperatorIntentPayload>(intent).RetryRoundKind ?? RetryRoundKind.Standard : null);
                var blocker = OperatorIntentEffectCheck.Evaluate(kernel.GetGoal(goal.Id), intent);
                if (blocker is not null)
                    kernel.RecordOperatorIntentBlocked(goal.Id, intent.Id, blocker, OperatorIntentEffectCheck.Describe(blocker));
                var outcome = (retryClarification == RetryClarificationHandling.Resumed
                    ? "Applied retry continuation to goal "
                    : $"{(blocker is null ? "Applied" : "AppliedBlocked")} {intent.Verb} to goal ") + goal.Id.Value[..8] +
                    (intent.TaskId is null ? "." : $" task {intent.TaskId[..Math.Min(8, intent.TaskId.Length)]}.");
                if (blocker is not null)
                    outcome += " " + OperatorIntentEffectCheck.Describe(blocker);
                outcome += AnswerOutcome(goal, intent);
                if (attributionRetirement is not null)
                    outcome += " " + attributionRetirement;
                if (routeNextRole is { } role)
                    outcome += $" next-role={role}";
                // Worker admission recognizes queued notes by their exact terminal suffix.
                outcome += OperatorRouteNoteAdmission.Outcome(goal, intent.TaskId, intent.Id);
                AddPendingCompletion(goal.Id.Value, intent.Id, outcome);
                lines.Add($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} goal={goal.Id.Value[..8]} result={(retryClarification == RetryClarificationHandling.Resumed ? "retry-resumed-pending-commit" : "applied-pending-commit")}");
                mutated = true;
                preserveHold = (appliedVerbs.Count == 0 || preserveHold) &&
                    (attributionRetirement is not null ||
                     intent.Verb is OperatorIntentVerbs.CriterionEvidenceSupersede or OperatorIntentVerbs.HumanInputDismiss ||
                     ShouldPreserveRecoveryHold(goal.CurrentHold, intent));
                appliedVerbs.Add(intent.Verb);
                if (!OperatorIntentBatchPolicy.CanShareTick(intent.Verb) &&
                    !OperatorIntentBatchPolicy.IsClarificationAnswer(intent))
                {
                    break;
                }
            }
            catch (AnswerApplicationRetryException ex) when (intent.Verb == OperatorIntentVerbs.Answer)
            {
                mutated = true;
                preserveHold = (appliedVerbs.Count == 0 || preserveHold) &&
                    OwnerQuestionAnswerHoldPreservation.ShouldPreserve(goal.CurrentHold, intent);
                lines.Add($"OPERATOR_INTENT id={intent.Id} verb=answer goal={goal.Id.Value[..8]} result=retryable reason={Sanitize(ex.Message)}");
                unapplied = intent;
                break;
            }
            catch (Exception ex)
            {
                pendingWait = null;
                goal = kernel.GetGoal(goal.Id);
                var outcome = $"Rejected {intent.Verb}: {Sanitize(ex.Message)}";
                _store.CompleteAsync(
                    intent.Id,
                    ClaimOwner,
                    OperatorIntentStatus.Rejected,
                    outcome,
                    _utcNow()).GetAwaiter().GetResult();
                lines.Add($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} goal={goal.Id.Value[..8]} result=rejected reason={Sanitize(ex.Message)}");
                if (ex is OperatorIntentAdjudicationRejectedException)
                {
                    rejectedAdjudication = true;
                    break;
                }
            }
        }

        // A failed note write must propagate, rather than reject the held retry.
        if (pendingWait is { } wait)
        {
            if (wait.Snapshot is { } snapshot && _store is SqliteOperatorIntentStore sqliteStore)
                sqliteStore.RecordWaitAsync(wait.IntentId, ClaimOwner, wait.Note, snapshot).GetAwaiter().GetResult();
            else
                _store.RecordWaitAsync(wait.IntentId, ClaimOwner, wait.Note).GetAwaiter().GetResult();
        }
        if (unapplied is { AdmissionExpiresAt: not null } && examinedThisTick is not null &&
            !examinedThisTick.Contains(unapplied.Id) && _store is SqliteOperatorIntentStore examinationStore)
        {
            examinationStore.RecordExaminationAsync(unapplied.Id, ClaimOwner).GetAwaiter().GetResult();
            examinedThisTick.Add(unapplied.Id);
        }

        return new OperatorIntentExecutionResult(mutated, lines)
        {
            RejectedAdjudication = rejectedAdjudication,
            PreserveGoalHold = appliedVerbs.Contains(OperatorIntentVerbs.TaskGraphRepair) || preserveHold,
            OnlyDismissedHumanInput = appliedVerbs is [OperatorIntentVerbs.HumanInputDismiss]
        };
    }

    private static (string Status, string? Attempt)? ReadTaskSnapshot(Goal goal, OperatorIntentRecord intent) =>
        intent.TaskId is { } taskId && goal.Tasks.FirstOrDefault(task => task.Id.Value == taskId) is { } task
            ? (task.Status.ToString(), TaskIntentAdmissionLimits.AttemptKey(task.LastDispatch?.DispatchedAt))
            : null;

    private TaskIntentAdmissionBound? EvaluateAdmissionBound(AgentOrchestratorKernel kernel, Goal goal, OperatorIntentRecord intent,
        (string Status, string? Attempt)? snapshot, HashSet<string>? examinedThisTick, DateTimeOffset now)
    {
        if (intent.SubmittedTaskStatus is { } submittedStatus &&
            snapshot != (submittedStatus, intent.SubmittedTaskAttempt) &&
            !WasRestoredAfterRetryClarification(kernel, goal, intent, snapshot))
            return TaskIntentAdmissionBound.TaskChanged;
        // Charge only a tick that left the intent unapplied. A repeat visit in that tick
        // can still apply it, even when that tick consumed the last examination.
        if (intent.TicksExamined >= _ticksExaminedLimit && examinedThisTick?.Contains(intent.Id) != true)
            return TaskIntentAdmissionBound.TicksExamined;
        return intent.AdmissionExpiresAt is { } ceiling && ceiling <= now ? TaskIntentAdmissionBound.WallCeiling : null;
    }

    private static bool WasRestoredAfterRetryClarification(AgentOrchestratorKernel kernel, Goal goal,
        OperatorIntentRecord intent, (string Status, string? Attempt)? snapshot)
    {
        if (intent.Verb != OperatorIntentVerbs.Retry || intent.TaskId is null ||
            intent.SubmittedTaskStatus != nameof(WorkTaskStatus.WaitingForHuman) ||
            snapshot is not { } current || current.Attempt != intent.SubmittedTaskAttempt)
            return false;

        var taskId = new TaskId(intent.TaskId);
        var clarification = FindRetryCauseClarification(kernel, goal.Id, taskId, RetryCauseFingerprint(intent));
        if (clarification?.AuthoritativeAnswer is not { } answer)
            return false;

        // The last blocking answer can restore the same attempt after the retry's own
        // question was answered. Require the restoration to still be the latest task change.
        var lastChange = goal.Timeline.LastOrDefault(item => item.TaskId == taskId && item.Kind is
            ProgressKind.TaskUpdated or ProgressKind.TaskStarted or ProgressKind.TaskCompleted or ProgressKind.TaskFailed or
            ProgressKind.TaskDispatchRecorded or ProgressKind.TaskProcessStarted or ProgressKind.TaskRetried or
            ProgressKind.TaskCancelled or ProgressKind.TaskDelegated or ProgressKind.TaskRedelegated or
            ProgressKind.TaskSubscriptionLimitReviewAcknowledged);
        if (lastChange is not { Kind: ProgressKind.TaskUpdated } || lastChange.OccurredAt < answer.AnsweredAt)
            return false;
        if (lastChange.Message == $"Human input resolved; restored task status to {current.Status}.")
            return true;

        // Redispatch restoration names the refused dispatch in the timeline event.
        return current.Status == nameof(WorkTaskStatus.Assigned) &&
            goal.FindTask(taskId).RetryAdmissionHistory.Any(receipt =>
                receipt.Decision == RetryAdmissionDecision.Prevented &&
                lastChange.Message == $"Human input resolved; returned task to Assigned for redispatch; abandoned unstarted dispatch {receipt.LinkedDispatchAt:O} whose start retry admission refused.");
    }

    private static bool ShouldPreserveRecoveryHold(GoalHoldState? hold, OperatorIntentRecord intent) =>
        hold?.State == GoalHoldState.StrandedVerifyingRepeated
            ? !OperatorIntentAdjudication.ReleasesCaseGHold(intent)
            : OwnerQuestionAnswerHoldPreservation.ShouldPreserve(hold, intent);

    public IReadOnlyList<string> RejectPending(
        string goalId, string reason, string? reasonCode = null, IReadOnlySet<string>? intentIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var lines = new List<string>();
        for (var count = 0; count < MaxIntentsPerGoalPerTick; count++)
        {
            var intent = (intentIds is null
                ? _store.ClaimNextAsync(goalId, ClaimOwner)
                : _store.ClaimNextInBatchAsync(goalId, ClaimOwner, intentIds)).GetAwaiter().GetResult();
            if (intent is null)
            {
                break;
            }

            var reasonCodeText = string.IsNullOrWhiteSpace(reasonCode)
                ? string.Empty
                : $" reasonCode={Sanitize(reasonCode)}";
            var outcome = $"Rejected {intent.Verb}:{reasonCodeText} {Sanitize(reason)}";
            _store.CompleteAsync(
                intent.Id,
                ClaimOwner,
                OperatorIntentStatus.Rejected,
                outcome,
                _utcNow()).GetAwaiter().GetResult();
            lines.Add(
                $"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} goal={ShortGoalId(goalId)} result=rejected{reasonCodeText} reason={Sanitize(reason)}");
        }

        return lines;
    }

    public void CompletePersisted(IReadOnlyCollection<GoalId> persistedGoalIds)
    {
        foreach (var goalId in persistedGoalIds)
        {
            if (!_pendingCompletions.TryGetValue(goalId.Value, out var completions))
            {
                continue;
            }

            while (completions.Count > 0)
            {
                var completion = completions[0];
                try
                {
                    _store.CompleteAsync(
                        completion.IntentId,
                        ClaimOwner,
                        OperatorIntentStatus.Applied,
                        completion.Outcome,
                        _utcNow()).GetAwaiter().GetResult();
                }
                catch when (IsTerminalForClaimOwner(completion.IntentId))
                {
                    // A completion already made this claimed row terminal; its effect must not be applied again.
                }
                completions.RemoveAt(0);
            }

            if (completions.Count == 0)
            {
                _pendingCompletions.Remove(goalId.Value);
            }
        }
    }

    private bool IsTerminalForClaimOwner(string intentId)
    {
        try
        {
            var stored = _store.GetAsync(intentId).GetAwaiter().GetResult();
            return stored is not null &&
                stored.ClaimOwner == ClaimOwner &&
                stored.Status is OperatorIntentStatus.Applied or OperatorIntentStatus.Rejected;
        }
        catch
        {
            return false;
        }
    }

    private static void ValidateCompletedDutyIntent(Goal goal, OperatorIntentRecord intent)
    {
        if (goal.Status == GoalStatus.Completed &&
            intent.Verb != OperatorIntentVerbs.HumanInputDismiss &&
            intent.Verb != OperatorIntentVerbs.CriterionEvidenceSupersede &&
            intent.Verb != OperatorIntentVerbs.CriterionEvidenceBindPublication &&
            (intent.Verb != OperatorIntentVerbs.CriterionEvidenceRecord ||
             !goal.CriterionEvidenceObligations.Any(item => item.Id ==
                 Deserialize<CriterionEvidenceReceiptOperatorIntentPayload>(intent).ObligationId && item.IsValidatedPostLanding)))
            throw new InvalidOperationException("Completed goals accept only evidence for their declared post-landing duties.");
    }

    private CriterionEvidenceObligation MapCriterionEvidenceWithCarry(
        AgentOrchestratorKernel kernel, Goal goal, CriterionEvidenceMappingOperatorIntentPayload mapping, string actor)
    {
        var carry = OperatorEvidenceRebindCarry.Plan(goal, mapping, _rebindCarryContext);
        var mapped = kernel.MapCriterionEvidenceOwner(
            goal.Id,
            mapping.CriterionIndex,
            mapping.CriterionVersion,
            mapping.Owner,
            actor,
            mapping.RequiredScope,
            mapping.FindingStableId,
            mapping.CandidateSha);
        if (carry is null)
            return mapped;

        return kernel.RecordCriterionEvidence(
            goal.Id, carry.ObligationId, CriterionEvidenceOwner.Operator, carry.CandidateSha,
            carry.ReceiptId, mapped.RequiredScope, passed: true, detail: carry.Detail);
    }

    private void Apply(
        AgentOrchestratorKernel kernel,
        Goal goal,
        OperatorIntentRecord intent,
        Action markGoalMutated,
        GoalLifecycleState? lifecycleState,
        out string? attributionRetirement,
        out AgentRole? routeNextRole)
    {
        attributionRetirement = null;
        routeNextRole = null;
        ValidateCompletedDutyIntent(goal, intent);
        switch (intent.Verb)
        {
            case OperatorIntentVerbs.IntegrationScope:
                ApplyIntegrationScope(kernel, goal, intent);
                return;
            case OperatorIntentVerbs.TaskGraphRepair:
                var plan = Deserialize<TaskGraphRepairOperatorIntentPayload>(intent);
                if (_store is SqliteOperatorIntentStore sqlite)
                    sqlite.SerializeGoalAdmission(goal.Id.Value, () =>
                    {
                        TaskGraphRepair.Apply(kernel, goal.Id, plan, sqlite.ListAdmittedTaskIds(goal));
                        return true;
                    });
                else
                    TaskGraphRepair.Apply(kernel, goal.Id, plan);
                return;
            case OperatorIntentVerbs.GateCancel:
                (GateCancellation ?? throw new InvalidOperationException("gate-cancel-unavailable")).Apply(kernel, goal, intent, _utcNow());
                return;
            case OperatorIntentVerbs.AttributionResolve:
                attributionRetirement =
                    (AttributionResolution ?? throw new InvalidOperationException("attribution-resolution-unavailable"))
                        .Apply(kernel, goal, intent, _utcNow());
                return;
            case OperatorIntentVerbs.ObligationRebind:
                ObligationRebindIntentHandler.Apply(kernel, goal, intent,
                    _orchestratorDirectory ?? throw new InvalidOperationException("obligation-rebind-unavailable"),
                    _goalHeadResolver?.Invoke(goal.Id));
                return;
            case OperatorIntentVerbs.MultiRepositoryLandingRepair:
                MultiRepositoryLandingRepairIntentHandler.Apply(goal,
                    LandingRepair ?? throw new InvalidOperationException("landing-repair-unavailable"));
                return;
            case OperatorIntentVerbs.ProviderReset:
                ProviderResetIntentHandler.Apply(kernel, goal, intent, _utcNow());
                return;
            case OperatorIntentVerbs.ApprovePolicyChange:
                var policyApproval = Deserialize<ApprovePolicyChangeOperatorIntentPayload>(intent);
                OperatorIntentPolicyApproval.Apply(
                    _decisions ?? throw new InvalidOperationException("Policy approval decision store is not configured."),
                    goal, intent, policyApproval, _utcNow(),
                    _policyChangeFingerprintResolver?.Invoke(goal.Id, policyApproval.CandidateSha));
                return;
            case OperatorIntentVerbs.Answer:
                ApplyAnswer(kernel, goal, intent);
                return;
            case OperatorIntentVerbs.HumanInputDismiss:
                HumanInputDismissIntentHandler.Apply(kernel, goal, Deserialize<HumanInputDismissOperatorIntentPayload>(intent));
                return;
            case OperatorIntentVerbs.GoalPriority:
                var priorityPayload = Deserialize<GoalPriorityOperatorIntentPayload>(intent);
                if (!GoalPriorities.TryParse(priorityPayload.Level, out var priority))
                    throw new InvalidOperationException($"Invalid goal priority '{priorityPayload.Level}'; valid levels: {GoalPriorities.ValidLevelsText}.");
                kernel.SetGoalPriority(goal.Id, priority, intent.Actor, priorityPayload.Rationale ?? "");
                return;
            case OperatorIntentVerbs.GoalNote:
                var note = Deserialize<GoalNoteOperatorIntentPayload>(intent);
                if (string.IsNullOrWhiteSpace(note.Text))
                    throw new InvalidOperationException("An operator goal note requires text.");
                kernel.RecordGoalPolicyDecision(goal.Id, $"Operator note: {note.Text}", null);
                return;
            case OperatorIntentVerbs.GoalIsolation:
                var isolationPayload = Deserialize<GoalIsolationOperatorIntentPayload>(intent);
                if (!GoalIsolations.TryParse(isolationPayload.Mode, out var isolation))
                    throw new InvalidOperationException($"Invalid goal isolation '{isolationPayload.Mode}'; valid modes: {GoalIsolations.ValidModesText}.");
                GoalIsolationCommands.Apply(kernel, goal.Id, isolation, intent.Actor, isolationPayload.Rationale ?? "");
                return;
            case OperatorIntentVerbs.CriterionEvidenceMap:
                var mapping = Deserialize<CriterionEvidenceMappingOperatorIntentPayload>(intent);
                MapCriterionEvidenceWithCarry(kernel, goal, mapping, intent.Actor);
                return;
            case OperatorIntentVerbs.CriterionEvidenceRecord:
                var receipt = Deserialize<CriterionEvidenceReceiptOperatorIntentPayload>(intent);
                var duty = goal.CriterionEvidenceObligations.SingleOrDefault(item => item.Id == receipt.ObligationId);
                var isPostLanding = duty?.Phase == CriterionEvidencePhase.PostLanding;
                if (isPostLanding && intent.ActorKind is not (OperatorActorKind.Human or OperatorActorKind.Agent))
                    throw new InvalidOperationException("Post-landing observations require an attributed human or agent actor.");
                if (receipt.Owner != CriterionEvidenceOwner.Operator)
                {
                    throw new InvalidOperationException(
                        "Only the conductor may record Acceptance-owned criterion evidence; operator intents may record Operator-owned observations only.");
                }
                kernel.RecordCriterionEvidence(
                    goal.Id,
                    receipt.ObligationId,
                    receipt.Owner,
                    receipt.CandidateSha,
                    receipt.ReceiptId,
                    receipt.Scope,
                    receipt.Passed,
                    receipt.Detail,
                    receipt.Observation,
                    isPostLanding ? intent.Actor : null,
                    isPostLanding ? intent.ActorKind : null);
                return;
            case OperatorIntentVerbs.CriterionEvidenceSupersede:
                var supersede = Deserialize<CriterionEvidenceSupersedeOperatorIntentPayload>(intent);
                goal.SupersedeCriterionEvidenceObligation(supersede.ObligationId, intent.Actor, supersede.Reason, _utcNow(), lifecycleState);
                return;
            case OperatorIntentVerbs.CriterionEvidenceRephase:
                var rephase = Deserialize<CriterionEvidenceRephaseOperatorIntentPayload>(intent);
                kernel.RephaseCriterionEvidenceObligation(goal.Id, rephase.ObligationId,
                    new CriterionObservationScope(rephase.ScopeKind, rephase.Condition, rephase.Target),
                    intent.Actor, rephase.Reason);
                return;
            case OperatorIntentVerbs.CriterionEvidenceBindPublication:
                var binding = Deserialize<CriterionEvidenceBindPublicationOperatorIntentPayload>(intent);
                var publication = ReadPromotionFact?.Invoke(goal.Id)
                    ?? throw new InvalidOperationException($"Goal '{goal.Id.Value}' has no stored promotion fact.");
                goal.BindPostLandingDutyToPublication(binding.ObligationId, publication, intent.Actor, binding.Reason, _utcNow());
                return;
            case OperatorIntentVerbs.CriterionEvidenceRepair:
                var repair = Deserialize<CriterionEvidenceRepairOperatorIntentPayload>(intent);
                kernel.RepairMalformedCriterionEvidenceObligation(
                    goal.Id,
                    repair.MalformedObligationId,
                    repair.CriterionIndex,
                    repair.CriterionVersion,
                    repair.Owner,
                    intent.Actor,
                    repair.Reason,
                    repair.RequiredScope,
                    repair.FindingStableId,
                    repair.CandidateSha);
                return;
        }

        if (intent.TaskId is null)
        {
            throw new InvalidOperationException($"Operator intent verb '{intent.Verb}' requires a task id.");
        }

        var taskId = new TaskId(intent.TaskId);
        var task = goal.Tasks.FirstOrDefault(task => task.Id == taskId);
        if (task is null)
        {
            throw new KeyNotFoundException($"Task '{intent.TaskId}' was not found in goal '{goal.Id.Value}'.");
        }

        switch (intent.Verb)
        {
            case OperatorIntentVerbs.CancelDispatch:
                ApplyCancelDispatch(kernel, goal, task, intent);
                break;

            case OperatorIntentVerbs.Progress:
                var progress = Deserialize<ProgressOperatorIntentPayload>(intent);
                var observedCandidate = progress.Status == WorkTaskStatus.Completed &&
                    task.LatestRetryAt is not null &&
                    task.LastDispatch?.ResultCommit is null
                    ? TryResolveGoalHead(goal.Id)
                    : null;
                if (progress.CompletionVerification is not null)
                {
                    OperatorProgressCompletion.Apply(kernel, goal, task, intent, progress, observedCandidate,
                        verification => kernel.RecordTaskVerification(goal.Id, taskId, verification));
                    break;
                }
                kernel.ReportTaskProgress(
                    goal.Id,
                    taskId,
                    progress.Status,
                    progress.Message,
                    observedCandidate,
                    correctionSource: intent.ActorKind == OperatorActorKind.Agent
                        ? CriteriaCorrectionSource.AgentIntent : CriteriaCorrectionSource.Operator);
                break;

            case OperatorIntentVerbs.Retry:
                var retry = Deserialize<RetryOperatorIntentPayload>(intent);
                var retryPolicy = AutonomyPolicy.Parse(retry.AutonomyPolicy);
                retryPolicy.ThrowIfDisallowed(AutonomyAction.Retry, OperatorIntentVerbs.Retry);
                AutonomyPolicyEvidence.Record(
                    kernel,
                    goal,
                    retryPolicy,
                    AutonomyAction.Retry,
                    OperatorIntentVerbs.Retry,
                    allowed: true);
                kernel.RetryTaskWithAuthoritativeFeedback(
                    goal.Id,
                    taskId,
                    retry.Message,
                    retryCause: retry.RetryCause.Value,
                    retryRoundKind: retry.RetryRoundKind,
                    invalidateDownstream: true,
                    correctionSource: intent.ActorKind == OperatorActorKind.Agent
                        ? CriteriaCorrectionSource.AgentIntent : CriteriaCorrectionSource.Operator);
                GoalLifecycleCommands.RecordCapabilityWarnings(
                    kernel,
                    goal.Id,
                    GoalObjectivePlanner.BuildCapabilityWarnings(retry.Message));
                break;

            case OperatorIntentVerbs.VerifyManual:
                var manual = Deserialize<ManualVerificationOperatorIntentPayload>(intent);
                kernel.RecordTaskVerification(goal.Id, taskId, manual.ResolveVerification(intent.CreatedAt));
                break;

            case OperatorIntentVerbs.Adjudicate:
                var adjudication = Deserialize<AdjudicateOperatorIntentPayload>(intent);
                routeNextRole = (_adjudication ?? throw new InvalidOperationException("Operator adjudication is not configured."))
                    .Apply(kernel, goal, task, intent, adjudication, _utcNow(),
                        cancelLatestProcess: CancelLatestProcess, markGoalMutated: markGoalMutated);
                break;

            default:
                throw new InvalidOperationException($"Unsupported operator intent verb '{intent.Verb}'.");
        }
    }

    private static RetryClarificationHandling HandleRetryClarification(
        AgentOrchestratorKernel kernel,
        Goal goal,
        OperatorIntentRecord intent,
        out IReadOnlyList<HumanInputRequest> blockers)
    {
        blockers = [];
        if (intent.Verb != OperatorIntentVerbs.Retry)
            return RetryClarificationHandling.NotRequired;

        var retry = Deserialize<RetryOperatorIntentPayload>(intent);
        if (retry.RetryCause is not null and not RetryCause.Unknown)
            return RetryClarificationHandling.NotRequired;

        if (intent.TaskId is null)
            throw new InvalidOperationException("Operator retry intent is missing its task identity.");

        var taskId = new TaskId(intent.TaskId);
        var blockerFingerprint = RetryCauseFingerprint(intent);
        var clarification = FindRetryCauseClarification(kernel, goal.Id, taskId, blockerFingerprint);
        if (clarification is null)
        {
            var created = kernel.RequestHumanInputDeduplicated(
                goal.Id,
                taskId,
                "The operator retry request has an Unknown retry cause. Classify the cause as " +
                "NewSourceFinding, NewTestFinding, CriterionEvidenceOwnerMismatch, " +
                "EnvironmentApparatusFailure, ContractClarification, MainDriftConflict, " +
                "ProviderInterruption, UnchangedContextRepeat, or ProviderBudgetRecovery. The original retry will resume automatically after this answer.",
                HumanWaitKind.SpecClarification,
                isAutoDefaultable: false,
                isDismissible: false,
                isAnswerRequired: true,
                isExternallyBlocked: false,
                blockerFingerprint: blockerFingerprint);
            blockers = [created.Request];
            return RetryClarificationHandling.AwaitingNewAnswer;
        }

        if (!clarification.IsCompleted)
        {
            blockers = [clarification];
            return RetryClarificationHandling.AwaitingExistingAnswer;
        }

        if (string.IsNullOrWhiteSpace(clarification.Answer) ||
            !Enum.TryParse<RetryCause>(clarification.Answer.Trim(), ignoreCase: true, out var cause) ||
            !Enum.IsDefined(cause) ||
            cause == RetryCause.Unknown)
        {
            return RequestRetryCauseCorrection(kernel, goal, taskId, blockerFingerprint, clarification.Id, out blockers);
        }

        // The retry intent is already durably claimed.  Preserve it until unrelated required
        // answers are complete, rather than asking the caller to race a second retry against
        // the lifecycle guard in RetryTaskCore.
        blockers = kernel.HumanInputRequests.Where(request =>
                request.GoalId == goal.Id &&
                request.TaskId == taskId &&
                !request.IsCompleted &&
                HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind) &&
                !IsRetryCauseClarification(request, blockerFingerprint))
            .OrderBy(request => request.RequestedAt)
            .ThenBy(request => request.Id.Value, StringComparer.Ordinal)
            .ToArray();
        if (blockers.Count > 0)
        {
            return RetryClarificationHandling.AwaitingOtherHumanInput;
        }

        kernel.RetryTaskWithAuthoritativeFeedback(
            goal.Id,
            taskId,
            retry.Message,
            retryCause: cause,
            retryRoundKind: retry.RetryRoundKind,
            invalidateDownstream: true,
            correctionSource: intent.ActorKind == OperatorActorKind.Human
                ? CriteriaCorrectionSource.Operator : CriteriaCorrectionSource.AgentIntent);
        GoalLifecycleCommands.RecordCapabilityWarnings(
            kernel,
            goal.Id,
            GoalObjectivePlanner.BuildCapabilityWarnings(retry.Message));
        return RetryClarificationHandling.Resumed;
    }

    private static string BuildRetryWaitNote(
        RetryClarificationHandling handling,
        IReadOnlyList<HumanInputRequest> blockers)
    {
        var needsCause = handling != RetryClarificationHandling.AwaitingOtherHumanInput;
        var reason = needsCause ? "awaiting-retry-cause" : "awaiting-task-human-input";
        var requests = blockers.Select(request =>
        {
            var command = needsCause
                ? $"answer {request.Id.Value} <cause>"
                : request.ResumeCommand == HumanInputRequest.BuildDefaultResumeCommand(request.Id)
                    ? $"answer {request.Id.Value} <answer>"
                    : request.ResumeCommand;
            return $"{request.Kind} request {request.Id.Value}: clear with {Sanitize(command)}";
        });
        return $"Held: {reason}; {string.Join("; ", requests)}.";
    }

    private static string RetryCauseFingerprint(OperatorIntentRecord intent) => $"operator-retry-cause:{intent.Id}";

    private static HumanInputRequest? FindRetryCauseClarification(
        AgentOrchestratorKernel kernel,
        GoalId goalId,
        TaskId taskId,
        string rootFingerprint)
    {
        var requests = kernel.HumanInputRequests
            .Where(request => request.GoalId == goalId && request.TaskId == taskId)
            .ToArray();
        var clarification = requests.SingleOrDefault(request =>
            string.Equals(request.BlockerFingerprint, rootFingerprint, StringComparison.Ordinal));
        while (clarification is not null)
        {
            var childFingerprint = $"{rootFingerprint}:correction:{clarification.Id.Value}";
            var correction = requests.SingleOrDefault(request =>
                string.Equals(request.BlockerFingerprint, childFingerprint, StringComparison.Ordinal));
            if (correction is null)
                return clarification;
            clarification = correction;
        }

        return null;
    }

    private static bool IsRetryCauseClarification(HumanInputRequest request, string rootFingerprint) =>
        string.Equals(request.BlockerFingerprint, rootFingerprint, StringComparison.Ordinal) ||
        request.BlockerFingerprint?.StartsWith(rootFingerprint + ":correction:", StringComparison.Ordinal) == true;

    private static RetryClarificationHandling RequestRetryCauseCorrection(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskId taskId,
        string blockerFingerprint,
        HumanInputRequestId answeredRequestId,
        out IReadOnlyList<HumanInputRequest> blockers)
    {
        var correctionFingerprint = $"{blockerFingerprint}:correction:{answeredRequestId.Value}";
        var correction = kernel.RequestHumanInputDeduplicated(
            goal.Id,
            taskId,
            "The retry cause answer was not a supported explicit retry cause. Answer with " +
            "NewSourceFinding, NewTestFinding, CriterionEvidenceOwnerMismatch, " +
            "EnvironmentApparatusFailure, ContractClarification, MainDriftConflict, " +
            "ProviderInterruption, UnchangedContextRepeat, or ProviderBudgetRecovery. The original retry remains pending and resumes automatically.",
            HumanWaitKind.SpecClarification,
            isAutoDefaultable: false,
            isDismissible: false,
            isAnswerRequired: true,
            isExternallyBlocked: false,
            blockerFingerprint: correctionFingerprint,
            questionFingerprint: correctionFingerprint,
            recordDuplicateSuppression: false);
        blockers = [correction.Request];
        return correction.WasReused
            ? RetryClarificationHandling.AwaitingExistingAnswer
            : RetryClarificationHandling.AwaitingNewAnswer;
    }

    private string? TryResolveGoalHead(GoalId goalId)
    {
        try
        {
            return _goalHeadResolver?.Invoke(goalId);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveGoalHead(string executionDirectory, GoalId goalId)
    {
        var worktreePath = GoalWorktrees.TryResolve(executionDirectory, goalId);
        if (worktreePath is null)
        {
            return null;
        }

        var head = GitCli.Run(worktreePath, "rev-parse", "HEAD");
        return head.Succeeded ? head.Output.Trim() : null;
    }

    private void AddPendingCompletion(string goalId, string intentId, string outcome)
    {
        if (!_pendingCompletions.TryGetValue(goalId, out var completions))
        {
            completions = [];
            _pendingCompletions.Add(goalId, completions);
        }

        completions.Add((intentId, outcome));
    }

    internal static string BuildApplicationMarker(OperatorIntentRecord intent) =>
        $"operator-intent:{intent.Id}";

    private static string ShortGoalId(string goalId) =>
        goalId[..Math.Min(8, goalId.Length)];

    private static T Deserialize<T>(OperatorIntentRecord intent)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(intent.PayloadJson, OperatorIntentJson.Options)
                ?? throw new InvalidOperationException("Payload was empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Operator intent '{intent.Id}' has an invalid {intent.Verb} payload: {ex.Message}",
                ex);
        }
    }

    private static string Sanitize(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();
}

internal static class OperatorIntentJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);
}
