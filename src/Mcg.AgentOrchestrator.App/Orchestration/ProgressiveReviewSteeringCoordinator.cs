using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record ProgressiveReviewSteeringResult(
    bool MutatedTaskState,
    IReadOnlyList<string> ProgressLines)
{
    public static ProgressiveReviewSteeringResult None { get; } = new(false, []);
}

internal sealed record ProgressiveReviewSteeringOptions(
    int PerRoundSteerCap = 1,
    TimeSpan? MaxResumeSessionAge = null,
    int MaxResumeTranscriptTokens = 64000,
    bool WriteTerminalCancelProofArtifacts = true)
{
    public TimeSpan EffectiveMaxResumeSessionAge => MaxResumeSessionAge ?? TimeSpan.FromMinutes(60);
}

internal sealed class ProgressiveReviewSteeringCoordinator
{
    private static readonly JsonSerializerOptions HeartbeatJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly OrchestratorWorkspace _workspace;
    private readonly IReadOnlyList<AgentDefinition> _agents;
    private readonly WorkerProfileCatalog _profiles;
    private readonly IModelProviderRegistry _providers;
    private readonly IProgressiveReviewSteeringStore _store;
    private readonly ICollaborationItemStore _collaborationStore;
    private readonly ProgressiveReviewSteeringOptions _options;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<int, bool> _isProcessRunning;
    private readonly Func<int, SpawnProcessIdentity?> _readProcessIdentity;
    private readonly Func<TaskProcessRecord, IReadOnlyList<int>> _getLineageDescendants;
    private readonly Func<AgentOrchestratorKernel, GoalId, TaskId, TaskProcessRecord> _cancelProcess;
    private readonly Func<AgentOrchestratorKernel, GoalId, TaskId, ProviderAvailabilityResolver?, TaskProcessRecord> _startProcess;
    private readonly Action<AgentOrchestratorKernel, Goal, TaskSpec, string>? _prepareFreshDispatch;
    private readonly Action<AgentOrchestratorKernel, Goal, TaskSpec, string, ConductorAutonomyPolicy?>? _prepareFreshDispatchWithPolicy;
    private readonly Func<string, string?> _headResolver;
    private readonly Func<string, string?, string?, bool> _capturedHeadIsAncestor;
    private readonly Func<ProviderAvailabilityResolver>? _createProviderAvailability;

    public ProgressiveReviewSteeringCoordinator(
        OrchestratorWorkspace workspace,
        IReadOnlyList<AgentDefinition> agents,
        WorkerProfileCatalog profiles,
        IModelProviderRegistry providers,
        IProgressiveReviewSteeringStore? store = null,
        ICollaborationItemStore? collaborationStore = null,
        ProgressiveReviewSteeringOptions? options = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<int, bool>? isProcessRunning = null,
        Func<TaskProcessRecord, IReadOnlyList<int>>? getLineageDescendants = null,
        Func<AgentOrchestratorKernel, GoalId, TaskId, TaskProcessRecord>? cancelProcess = null,
        Func<AgentOrchestratorKernel, GoalId, TaskId, TaskProcessRecord>? startProcess = null,
        Action<AgentOrchestratorKernel, Goal, TaskSpec, string>? prepareFreshDispatch = null,
        Func<string, string?>? headResolver = null,
        Func<string, string?, string?, bool>? capturedHeadIsAncestor = null,
        Action<AgentOrchestratorKernel, Goal, TaskSpec, string, ConductorAutonomyPolicy?>? prepareFreshDispatchWithPolicy = null,
        Func<int, SpawnProcessIdentity?>? readProcessIdentity = null,
        Func<int, DateTimeOffset, IReadOnlyList<int>>? listConservativeLineageDescendants = null,
        Func<ProviderAvailabilityResolver>? createProviderAvailability = null)
    {
        _workspace = workspace;
        _agents = agents;
        _profiles = profiles;
        _providers = providers;
        _store = store ?? SqliteProgressiveReviewSteeringStore.ForDirectory(workspace.OrchestratorDirectory);
        _collaborationStore = collaborationStore ?? CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        _options = options ?? new ProgressiveReviewSteeringOptions();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _isProcessRunning = isProcessRunning ?? IsProcessRunning;
        _readProcessIdentity = readProcessIdentity ?? DispatchProcessIdentityEvidence.ReadCurrent;
        _getLineageDescendants = getLineageDescendants ??
            (process => GetLiveLineageDescendants(process, listConservativeLineageDescendants));
        _cancelProcess = cancelProcess ?? ((kernel, goalId, taskId) => new BackgroundDispatchRunner().CancelLatestProcess(kernel, goalId, taskId));
        _startProcess = startProcess is null ? (kernel, goalId, taskId, availability) =>
        {
            var dispatchedAt = kernel.GetTask(goalId, taskId).LastDispatch!.DispatchedAt;
            var launchGate = ProviderHoldDispatchLaunchGate.ForWorkspace(workspace, profiles, availability, _utcNow);
            try
            {
                return new BackgroundDispatchRunner(launchGate: launchGate)
                {
                    NodeDependencyInstall = WorkerNodeDependencyInstallSource.For(workspace.ProjectHomeDirectoryOrNull),
                    DeclaredToolHomes = () => AcceptanceGateEngineSettings.Load(
                        workspace.RootDirectory, workspace.ProjectHomeDirectoryOrNull).DeclaredToolHomes
                }.StartLatestDispatch(kernel, goalId, taskId, workspace.LogDirectory,
                    taskIntentAdmission: SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory)
                        .GetPreparedAdmission(goalId.Value, taskId.Value, dispatchedAt));
            }
            catch (DispatchLaunchRefusedException ex) when (ex.Refusal is ProviderHoldLaunchRefusal hold)
            {
                kernel.DiscardUnstartedPreparedDispatch(goalId, taskId, dispatchedAt,
                    "Steering restart preparation discarded because its provider is unavailable.");
                throw new ProviderUnavailableDispatchException(hold.Diagnostic);
            }
        } : (kernel, goalId, taskId, _) => startProcess(kernel, goalId, taskId);
        _prepareFreshDispatch = prepareFreshDispatch;
        _prepareFreshDispatchWithPolicy = prepareFreshDispatchWithPolicy;
        _headResolver = headResolver ?? TryResolveHead;
        _capturedHeadIsAncestor = capturedHeadIsAncestor ?? CapturedHeadIsAncestor;
        _createProviderAvailability = createProviderAvailability;
    }

    public static ProgressiveReviewSteeringCoordinator CreateDefault(
        OrchestratorWorkspace workspace,
        IReadOnlyList<AgentDefinition> agents,
        WorkerProfileCatalog profiles,
        IModelProviderRegistry providers)
    {
        return new ProgressiveReviewSteeringCoordinator(workspace, agents, profiles, providers,
            createProviderAvailability: () => ProviderAvailabilityResolver.ForWorkspace(workspace, profiles));
    }

    internal bool HasPendingIntent(Goal goal) =>
        _store.HasPendingIntentAsync(goal.Id.Value).GetAwaiter().GetResult();

    internal bool CanExecutePending(Goal goal, ConductorDriver driver, TimeSpan? watchInterval) =>
        watchInterval is not null &&
        GoalLifecycle.ResolveState(goal, driver.GetFacts(goal)) == GoalLifecycleState.Running &&
        HasPendingIntent(goal);

    public ProgressiveReviewSteeringResult ExecutePending(
        AgentOrchestratorKernel kernel,
        Goal goal,
        ConductorAutonomyPolicy? conductorPolicy = null)
    {
        var lines = new List<string>();
        try
        {
            return ExecutePendingCore(kernel, goal, lines, conductorPolicy);
        }
        catch (Exception ex)
        {
            lines.Add($"STEER goal={Short(goal.Id.Value)} result=advisory-error error={ProgressiveReviewGlanceCoordinator.BoundSingleLineForSteering(ex.Message, 300)}");
            return new ProgressiveReviewSteeringResult(false, lines);
        }
    }

    private ProgressiveReviewSteeringResult ExecutePendingCore(
        AgentOrchestratorKernel kernel,
        Goal goal,
        List<string> lines,
        ConductorAutonomyPolicy? conductorPolicy)
    {
        var intent = _store.ReserveNextPendingAsync(goal.Id.Value).GetAwaiter().GetResult();
        if (intent is null)
            return ProgressiveReviewSteeringResult.None;

        try
        {
            return ExecuteReservedIntent(kernel, goal, lines, intent, conductorPolicy);
        }
        catch (Exception ex)
        {
            var now = _utcNow();
            var reason = $"steering exception: {ProgressiveReviewGlanceCoordinator.BoundSingleLineForSteering(ex.Message, 300)}";
            var disposition = EnsureCancelledDispatchIsRecoverable(kernel, intent, "steering-exception");
            AppendFailSafeReceipt(intent, reason, "operator-attention", now);
            RaiseAttention(intent, $"{reason}. Cancel disposition: {disposition}");
            _store.CompleteIntentAsync(intent.Id, now).GetAwaiter().GetResult();
            lines.Add($"STEER goal={Short(intent.GoalId)} task={Short(intent.TaskId)} result=operator-attention reason=exception");
            return new ProgressiveReviewSteeringResult(true, lines);
        }
    }

    private ProgressiveReviewSteeringResult ExecuteReservedIntent(
        AgentOrchestratorKernel kernel,
        Goal goal,
        List<string> lines,
        ProgressiveReviewSteerIntent intent,
        ConductorAutonomyPolicy? conductorPolicy)
    {
        var taskId = new TaskId(intent.TaskId);
        var now = _utcNow();
        var priorReceipts = _store.CountReceiptsForRoundAsync(intent.RoundKey).GetAwaiter().GetResult();
        if (priorReceipts >= _options.PerRoundSteerCap)
        {
            AppendFailSafeReceipt(intent, "steer-cap-reached", "operator-attention", now);
            RaiseAttention(intent, "Per-round progressive-review steer cap reached; no second steer attempted.");
            _store.CompleteIntentAsync(intent.Id, now).GetAwaiter().GetResult();
            lines.Add($"STEER goal={Short(intent.GoalId)} task={Short(intent.TaskId)} result=operator-attention reason=steer-cap");
            return new ProgressiveReviewSteeringResult(true, lines);
        }

        var task = kernel.GetTask(goal.Id, taskId);
        if (task.LastDispatch is null || task.LastProcess is null || task.Status != WorkTaskStatus.Running)
        {
            AppendFailSafeReceipt(intent, "running dispatch unavailable", "operator-attention", now);
            RaiseAttention(intent, "Misdirection steer requested, but the target Developer dispatch is no longer live.");
            _store.CompleteIntentAsync(intent.Id, now).GetAwaiter().GetResult();
            lines.Add($"STEER goal={Short(intent.GoalId)} task={Short(intent.TaskId)} result=operator-attention reason=not-live");
            return new ProgressiveReviewSteeringResult(true, lines);
        }

        if (!IntentMatchesCurrentRunningRound(intent, task))
        {
            AppendFailSafeReceipt(intent, "stale-steer-intent: current running dispatch does not match trigger round", "operator-attention", now);
            RaiseAttention(intent, "Misdirection steer requested for a stale dispatch round; no cancel or resume was attempted.");
            _store.CompleteIntentAsync(intent.Id, now).GetAwaiter().GetResult();
            lines.Add($"STEER goal={Short(intent.GoalId)} task={Short(intent.TaskId)} result=operator-attention reason=stale-round");
            return new ProgressiveReviewSteeringResult(true, lines);
        }

        var originalDispatch = task.LastDispatch;
        var originalProcess = task.LastProcess;
        var originalRenderedContextPackage = CaptureRenderedContextPackage(originalDispatch);
        var cancelTimeOwnedProcessSet = CaptureCancelTimeOwnedProcessSet(originalProcess);
        var cancelled = _cancelProcess(kernel, goal.Id, taskId);
        TryRecordCancelPathNote(
            kernel,
            goal.Id,
            taskId,
            "path=progressive-review-steering disposition=restart-pending preservation=live-worktree");
        EnsureTerminalCancelProofArtifacts(cancelled, cancelTimeOwnedProcessSet, now);
        var cancelConfirmation = ConfirmTreeDead(cancelled, cancelTimeOwnedProcessSet);
        if (!cancelConfirmation.Confirmed)
        {
            var disposition = RequeueBehindUnconfirmedLiveProcess(
                kernel,
                intent,
                originalProcess,
                cancelConfirmation.Proof);
            TryRecordCancelPathNote(kernel, goal.Id, taskId, disposition);
            AppendFailSafeReceipt(intent, $"{cancelConfirmation.Proof}; {disposition}", "operator-attention", now);
            RaiseAttention(intent, $"Progressive-review steer suppressed because tree-death confirmation failed: {cancelConfirmation.Proof}. Cancel disposition: {disposition}");
            _store.CompleteIntentAsync(intent.Id, now).GetAwaiter().GetResult();
            lines.Add($"STEER goal={Short(intent.GoalId)} task={Short(intent.TaskId)} result=operator-attention reason=tree-death-unconfirmed");
            return new ProgressiveReviewSteeringResult(true, lines);
        }

        var effectiveGuidanceText = BuildCurrentSteeringGuidance(goal, task, originalDispatch, intent);
        var effectiveInputsHash = BuildCurrentSteeringInputsHash(goal, task, originalDispatch, intent);
        var effectiveIntent = intent with
        {
            GuidanceText = effectiveGuidanceText,
            InputsHash = effectiveInputsHash
        };

        kernel.RecordTaskNote(goal.Id, taskId, effectiveGuidanceText,
            CriteriaCorrectionSource.AgentIntent);
        kernel.RequeueInterruptedDispatch(
            goal.Id,
            taskId,
            "ProgressiveReviewSteer: cancelled misdirected Developer dispatch; restarting with guidance.",
            RetryCause.ContractClarification);
        var refreshedGoal = kernel.GetGoal(goal.Id);
        var refreshedTask = refreshedGoal.Tasks.Single(candidate => candidate.Id == taskId);
        var admission = BuildAdmission(refreshedGoal, refreshedTask, originalDispatch, originalProcess, intent);
        var resume = admission.AllowsResume;
        var decision = resume ? "warm-resume" : "fresh-dispatch";
        var admissionChecks = admission.Checks.Select(check => $"{check.Kind}:{check.Status}:{check.Reason}").ToList();
        TaskProcessRecord started;
        TaskDispatchRecord? startedDispatch = null;
        try
        {
            var availability = _createProviderAvailability?.Invoke();
            if (resume && availability?.GetUnavailableForProfile(originalDispatch.WorkerName) is { } warmUnavailable)
            {
                resume = false;
                decision = "fresh-dispatch";
                admissionChecks.Add($"{ProviderUnavailableHold.ReasonCode}:{warmUnavailable.Details}");
            }

            if (resume)
                PrepareWarmResumeDispatch(
                    kernel,
                    refreshedGoal,
                    refreshedTask,
                    originalDispatch,
                    originalRenderedContextPackage,
                    effectiveGuidanceText);
            else
                PrepareFreshDispatchWithGuidance(
                    kernel,
                    refreshedGoal,
                    refreshedTask,
                    effectiveGuidanceText,
                    conductorPolicy,
                    availability);

            startedDispatch = kernel.GetTask(goal.Id, taskId).LastDispatch;
            started = _startProcess(kernel, goal.Id, taskId, availability);
        }
        catch (ProviderUnavailableDispatchException ex)
        {
            var heldAt = _utcNow();
            var holdReceipt = BuildReceipt(effectiveIntent, cancelConfirmation.Proof, decision, admissionChecks,
                originalDispatch, originalProcess, null, null, ex.Diagnostic.ToLine(), heldAt);
            _store.AppendReceiptAsync(holdReceipt).GetAwaiter().GetResult();
            _store.CompleteIntentAsync(intent.Id, heldAt).GetAwaiter().GetResult();
            lines.Add(ex.Diagnostic.ToLine());
            return new ProgressiveReviewSteeringResult(true, lines);
        }
        catch (Exception ex)
        {
            var disposition = EnsureCancelledDispatchIsRecoverable(kernel, effectiveIntent, "restart-failed");
            var failureReceipt = BuildReceipt(
                effectiveIntent,
                cancelConfirmation.Proof,
                "operator-attention",
                [.. admissionChecks, $"RestartDecision:{decision}"],
                originalDispatch,
                originalProcess,
                startedDispatch,
                null,
                $"steer-restart-failed: {ProgressiveReviewGlanceCoordinator.BoundSingleLineForSteering(ex.Message, 300)}; {disposition}",
                _utcNow());
            _store.AppendReceiptAsync(failureReceipt).GetAwaiter().GetResult();
            RaiseAttention(intent, $"Progressive-review steer restart failed after confirmed cancel ({decision}): {ex.Message}. Cancel disposition: {disposition}");
            _store.CompleteIntentAsync(intent.Id, _utcNow()).GetAwaiter().GetResult();
            lines.Add($"STEER goal={Short(intent.GoalId)} task={Short(intent.TaskId)} result=operator-attention reason=restart-failed receipt={failureReceipt.Id}");
            return new ProgressiveReviewSteeringResult(true, lines);
        }

        var receipt = BuildReceipt(
            effectiveIntent,
            cancelConfirmation.Proof,
            decision,
            admissionChecks,
            originalDispatch,
            originalProcess,
            kernel.GetTask(goal.Id, taskId).LastDispatch,
            started,
            "steer-started",
            _utcNow());
        TryRecordCancelPathNote(
            kernel,
            goal.Id,
            taskId,
            $"path=progressive-review-steering disposition={decision} preservation=running-worker-worktree");
        _store.AppendReceiptAsync(receipt).GetAwaiter().GetResult();
        _store.CompleteIntentAsync(intent.Id, _utcNow()).GetAwaiter().GetResult();
        lines.Add($"STEER goal={Short(intent.GoalId)} task={Short(intent.TaskId)} result={decision} receipt={receipt.Id}");
        return new ProgressiveReviewSteeringResult(true, lines);
    }

    private string EnsureCancelledDispatchIsRecoverable(
        AgentOrchestratorKernel kernel,
        ProgressiveReviewSteerIntent intent,
        string cancelPath)
    {
        TaskSpec task;
        try
        {
            task = kernel.GetTask(new GoalId(intent.GoalId), new TaskId(intent.TaskId));
        }
        catch (Exception ex)
        {
            return $"path=progressive-review-steering/{cancelPath} disposition=task-unavailable error={Bound(ex.Message)}";
        }

        var restartFailedAfterConfirmedCancel =
            string.Equals(cancelPath, "restart-failed", StringComparison.Ordinal) &&
            (task.Status is WorkTaskStatus.Pending or WorkTaskStatus.Assigned or WorkTaskStatus.Running) &&
            task.LastProcess is null;
        if (task.Status != WorkTaskStatus.Cancelled && !restartFailedAfterConfirmedCancel)
            return $"path=progressive-review-steering/{cancelPath} disposition=not-cancelled";

        var workingDirectory = task.LastDispatch?.WorkingDirectory ??
            _workspace.ResolveExecutionDirectory(new GoalId(intent.GoalId));
        var preservation = PreserveWorktreeEdits(workingDirectory, intent, cancelPath);
        if (task.Status is WorkTaskStatus.Cancelled or WorkTaskStatus.Running)
        {
            try
            {
                kernel.RequeueInterruptedDispatch(
                    new GoalId(intent.GoalId),
                    new TaskId(intent.TaskId),
                    $"ProgressiveReviewSteer: cancellation path {cancelPath} did not restart; preserved edits and requeued.",
                    RetryCause.ContractClarification);
                task = kernel.GetTask(new GoalId(intent.GoalId), new TaskId(intent.TaskId));
            }
            catch (Exception ex)
            {
                preservation += $" requeue-failed={Bound(ex.Message)}";
            }
        }

        var disposition = $"path=progressive-review-steering/{cancelPath} preservation={preservation} disposition={task.Status}";
        try
        {
            kernel.RecordTaskNote(new GoalId(intent.GoalId), new TaskId(intent.TaskId), $"ProgressiveReviewSteerCancelPath {disposition}");
        }
        catch
        {
            // The returned disposition is also written to the steering receipt and operator attention.
        }
        return disposition;
    }

    private static string RequeueBehindUnconfirmedLiveProcess(
        AgentOrchestratorKernel kernel,
        ProgressiveReviewSteerIntent intent,
        TaskProcessRecord originalProcess,
        string proof)
    {
        var goalId = new GoalId(intent.GoalId);
        var taskId = new TaskId(intent.TaskId);
        var preservation = PreserveWorktreeEdits(
            originalProcess.WorkingDirectory,
            intent,
            "tree-death-unconfirmed");
        kernel.RequeueInterruptedDispatch(
            goalId,
            taskId,
            $"ProgressiveReviewSteer: cancel tree death is unconfirmed ({proof}); requeued behind retained process liveness evidence.",
            RetryCause.ContractClarification);
        kernel.RecordTaskProcessRefreshed(goalId, taskId, originalProcess, verification: null);
        var task = kernel.GetTask(goalId, taskId);
        return $"path=progressive-review-steering/tree-death-unconfirmed disposition={task.Status} preservation={preservation} hold=retained-live-process";
    }

    private static string PreserveWorktreeEdits(
        string workingDirectory,
        ProgressiveReviewSteerIntent intent,
        string cancelPath) =>
        WorktreeEditPreservation.Preserve(workingDirectory,
            $"progressive-review-stranded-{Short(intent.GoalId)}-{Short(intent.TaskId)}-{cancelPath}");

    private static string Bound(string? value) =>
        ProgressiveReviewGlanceCoordinator.BoundSingleLineForSteering(value, 240).Replace(' ', '-');

    private static void TryRecordCancelPathNote(
        AgentOrchestratorKernel kernel,
        GoalId goalId,
        TaskId taskId,
        string disposition)
    {
        try
        {
            kernel.RecordTaskNote(goalId, taskId, $"ProgressiveReviewSteerCancelPath {disposition}");
        }
        catch
        {
            // Steering receipts and operator attention retain the disposition if task-note persistence fails.
        }
    }

    private InquiryAdmissionDecision BuildAdmission(
        Goal goal,
        TaskSpec task,
        TaskDispatchRecord originalDispatch,
        TaskProcessRecord originalProcess,
        ProgressiveReviewSteerIntent intent)
    {
        var currentWorktree = _workspace.ResolveExecutionDirectory(goal.Id);
        var currentHead = _headResolver(currentWorktree);
        var requestedProvider = ResolveCurrentProviderKind(task);
        var requestedModel = ResolveCurrentModelName(goal, task);
        var latestIntegrationChange = LatestIntegrationChangeAfter(_workspace.GoalLifecycleEventsDirectory, goal.Id, originalDispatch.DispatchedAt);
        var uncapturedCriteriaCorrection = FindUncapturedCriteriaCorrection(goal, originalDispatch.DispatchedAt);
        var context = new InquiryAdmissionContext(
            goal.Id,
            task.Id,
            AgentRole.Developer,
            requestedProvider,
            requestedModel,
            currentWorktree,
            currentHead,
            _capturedHeadIsAncestor(currentWorktree, originalDispatch.WorktreeHeadSha, currentHead),
            _utcNow(),
            uncapturedCriteriaCorrection?.RecordedAt,
            latestIntegrationChange,
            false,
            Math.Max(1, EstimateTokens(ProgressiveReviewGlanceCoordinator.ReadTranscriptTail(originalProcess))),
            CriteriaCorrectionSinceCapture: uncapturedCriteriaCorrection is not null);
        var decision = InquiryResumeAdmission.Evaluate(
            goal,
            task,
            originalDispatch,
            context,
            new InquiryAdmissionOptions(_options.EffectiveMaxResumeSessionAge, _options.MaxResumeTranscriptTokens));
        return decision with
        {
            Checks = decision.Checks.Concat([
                BuildAcceptanceCriteriaHashCheck(goal, originalDispatch),
                BuildBranchMovementCheck(originalDispatch, currentHead, context.CapturedHeadIsAncestorOfCurrentHead),
                BuildMainIntegrationMovementCheck(latestIntegrationChange, originalDispatch.DispatchedAt)
            ]).ToArray()
        };
    }

    private void PrepareWarmResumeDispatch(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task,
        TaskDispatchRecord originalDispatch,
        string? originalRenderedContextPackage,
        string guidanceText)
    {
        var promptText = guidanceText;
        WorkerContextPackageReceipt? contextPackageReceipt = null;
        if (originalDispatch.ContextPackageReceipt is { } originalReceipt)
        {
            if (originalRenderedContextPackage is null)
            {
                throw new WorkerContextPreparationException(
                    new LogicalArtifactIdentity("context/originating-rendered-package.md"),
                    "originating-package-unavailable",
                    "Warm steering cannot recover the complete rendered context package from the originating attempt.");
            }

            var package = new WorkerContextPackageBuilder().RehydrateAndAppendInlineArtifact(
                task.RequiredRole,
                originalDispatch.WorkingDirectory,
                originalRenderedContextPackage,
                originalReceipt,
                new LogicalArtifactIdentity("steering/progressive-review-guidance.md"),
                Encoding.UTF8.GetBytes(guidanceText));
            promptText = WorkerContextPackageBuilder.Render(package);
            contextPackageReceipt = WorkerContextPackageBuilder.CreateReceipt(package);
        }

        var promptPath = WriteGuidancePrompt(goal.Id, task.Id, originalDispatch.WorkerName, promptText);
        var command = BuildWarmResumeCommand(originalDispatch);
        kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord(
            originalDispatch.WorkerName,
            command,
            originalDispatch.WorkingDirectory,
            _utcNow(),
            originalDispatch.ProviderName,
            originalDispatch.ModelName,
            originalDispatch.ReasoningEffort,
            originalDispatch.TaskComplexity,
            promptText.Length,
            originalDispatch.UsesComplexModel,
            PromptPath: promptPath,
            WorkerProviderKind: originalDispatch.WorkerProviderKind,
            ReasoningEffortReason: originalDispatch.ReasoningEffortReason,
            DispatchLane: originalDispatch.DispatchLane,
            ModelSelectionReason: "progressive-review-steer:warm-resume",
            ProviderSessionId: originalDispatch.ProviderSessionId,
            WorktreeHeadSha: originalDispatch.WorktreeHeadSha,
            DirtyStateHash: originalDispatch.DirtyStateHash,
            ReviewFindingTouchedAnchors: originalDispatch.ReviewFindingTouchedAnchors,
            ReviewFindingTouchProofDiagnostic: originalDispatch.ReviewFindingTouchProofDiagnostic,
            ReviewRetryCap: originalDispatch.ReviewRetryCap,
            ContextPackageReceipt: contextPackageReceipt,
            ReviewerIntegrationBranch: _workspace.IntegrationBranch));
    }

    private static string? CaptureRenderedContextPackage(TaskDispatchRecord originalDispatch)
    {
        if (originalDispatch.ContextPackageReceipt is null)
            return null;

        return TryReadText(originalDispatch.PromptPath, out var renderedPackage)
            ? renderedPackage
            : null;
    }

    private void PrepareRawFreshSubscriptionDispatch(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task,
        string guidanceText,
        ConductorAutonomyPolicy? conductorPolicy,
        ProviderAvailabilityResolver? availability)
    {
        _ = guidanceText;
        new GoalDispatchOperations().SubscriptionDispatchTask(
            kernel,
            _workspace,
            goal,
            task,
            _agents,
            _profiles,
            providers: _providers,
            conductorPolicy: conductorPolicy,
            providerAvailability: availability);
    }

    private void PrepareFreshDispatchWithGuidance(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task,
        string guidanceText,
        ConductorAutonomyPolicy? conductorPolicy,
        ProviderAvailabilityResolver? availability)
    {
        if (_prepareFreshDispatchWithPolicy is not null)
            _prepareFreshDispatchWithPolicy(kernel, goal, task, guidanceText, conductorPolicy);
        else if (_prepareFreshDispatch is null)
            PrepareRawFreshSubscriptionDispatch(kernel, goal, task, guidanceText, conductorPolicy, availability);
        else
            _prepareFreshDispatch(kernel, goal, task, guidanceText);
        var prepared = kernel.GetTask(goal.Id, task.Id).LastDispatch
            ?? throw new InvalidOperationException("Fresh steering fallback did not produce a dispatch record.");
        var freshPrompt = TryReadText(prepared.PromptPath, out var preparedPrompt)
            ? preparedPrompt
            : string.Empty;
        if (prepared.ContextPackageReceipt is { } receipt)
        {
            if (string.IsNullOrWhiteSpace(freshPrompt) ||
                !freshPrompt.Contains(receipt.SemanticPackageId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Fresh steering produced a typed receipt that is not bound to its rendered launch package.");
            }

            // The guidance task note was recorded before fresh preparation, so it is already authoritative
            // timeline content covered by this receipt. Do not append bytes after package hashing.
            kernel.ReplacePreparedTaskDispatch(
                goal.Id,
                task.Id,
                prepared with { ModelSelectionReason = "progressive-review-steer:fresh-fallback" });
            return;
        }

        var guidedPrompt = string.IsNullOrWhiteSpace(freshPrompt)
            ? guidanceText
            : $"{guidanceText}{Environment.NewLine}{Environment.NewLine}---{Environment.NewLine}{Environment.NewLine}{freshPrompt}";
        var promptPath = WriteGuidancePrompt(goal.Id, task.Id, prepared.WorkerName, guidedPrompt);
        var command = RewritePromptPath(prepared.Command, prepared.PromptPath, promptPath);
        kernel.ReplacePreparedTaskDispatch(
            goal.Id,
            task.Id,
            prepared with
            {
                Command = command,
                PromptPath = promptPath,
                PromptCharacterCount = guidedPrompt.Length,
                ModelSelectionReason = "progressive-review-steer:fresh-fallback"
            });
    }

    private ProgressiveReviewSteerReceipt BuildReceipt(
        ProgressiveReviewSteerIntent intent,
        string cancelConfirmation,
        string decision,
        IReadOnlyList<string> admissionChecks,
        TaskDispatchRecord originalDispatch,
        TaskProcessRecord originalProcess,
        TaskDispatchRecord? startedDispatch,
        TaskProcessRecord? startedProcess,
        string outcome,
        DateTimeOffset createdAt)
    {
        var cancelledWall = originalProcess.CompletedAt is { } completed
            ? completed - originalProcess.StartedAt
            : _utcNow() - originalDispatch.DispatchedAt;
        return new ProgressiveReviewSteerReceipt(
            Guid.NewGuid().ToString("n"),
            intent.Id,
            intent.GoalId,
            intent.TaskId,
            intent.RoundKey,
            intent.TriggerGlanceId,
            intent.InputsHash,
            intent.MisdirectionEvidence,
            cancelConfirmation,
            decision,
            admissionChecks,
            intent.GuidanceText,
            EstimateDispatchInputTokens(originalDispatch) ?? 0,
            EstimateProcessOutputTokens(originalProcess),
            EstimateDispatchInputTokens(startedDispatch) ?? EstimateTokens(intent.GuidanceText),
            EstimateProcessOutputTokens(startedProcess),
            Math.Max(0, (long)cancelledWall.TotalMilliseconds),
            EstimateProcessWallMilliseconds(startedProcess, createdAt),
            outcome,
            createdAt);
    }

    private string BuildCurrentSteeringGuidance(
        Goal goal,
        TaskSpec task,
        TaskDispatchRecord originalDispatch,
        ProgressiveReviewSteerIntent intent)
    {
        var workingDirectory = originalDispatch.WorkingDirectory;
        var acceptanceSection = BuildAcceptanceSection(goal, task, 4000);
        var overlay = FormatCriteriaCorrectionOverlay(goal.EffectiveAcceptanceCriteriaCorrections);
        var changedFiles = TryGetChangedFiles(workingDirectory);
        return $"""
ProgressiveReviewSteer guidance. Treat this message as authoritative over remembered session context.

Freshness envelope:
- Goal id: {goal.Id.Value}
- Task id: {task.Id.Value}
- Worktree HEAD at steer time: {_headResolver(workingDirectory) ?? "(unknown)"}
- Worktree diff at steer time:
{BoundBlock(TryReadDiff(workingDirectory, originalDispatch.BaseCommit), 8000)}

Current acceptance criteria:
{acceptanceSection}

Active criteria-correction overlay:
{FormatBullets(overlay)}

Changed files at steer time:
{FormatBullets(changedFiles)}

Misdirection evidence:
{intent.MisdirectionEvidence}

Corrective direction:
{intent.CorrectiveDirection}
""";
    }

    private string BuildCurrentSteeringInputsHash(
        Goal goal,
        TaskSpec task,
        TaskDispatchRecord originalDispatch,
        ProgressiveReviewSteerIntent intent)
    {
        var inputs = new ProgressiveReviewSteeringHashInputs(
            goal.Id.Value,
            task.Id.Value,
            AgentRole.Developer.ToString(),
            originalDispatch.ProviderSessionId ?? "(no-session)",
            _headResolver(originalDispatch.WorkingDirectory) ?? "(unknown-head)",
            intent.GlanceVerdictTimestamp,
            $"sha256:{HashText(BuildAcceptanceSection(goal, task, int.MaxValue))}",
            $"sha256:{HashLines(FormatCriteriaCorrectionOverlay(goal.EffectiveAcceptanceCriteriaCorrections))}");
        var text = JsonSerializer.Serialize(inputs, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return $"sha256:{HashText(text)}";
    }

    private void AppendFailSafeReceipt(ProgressiveReviewSteerIntent intent, string cancelConfirmation, string outcome, DateTimeOffset now)
    {
        _store.AppendReceiptAsync(new ProgressiveReviewSteerReceipt(
            Guid.NewGuid().ToString("n"),
            intent.Id,
            intent.GoalId,
            intent.TaskId,
            intent.RoundKey,
            intent.TriggerGlanceId,
            intent.InputsHash,
            intent.MisdirectionEvidence,
            cancelConfirmation,
            "operator-attention",
            ["not-attempted"],
            intent.GuidanceText,
            0,
            0,
            0,
            0,
            0,
            0,
            outcome,
            now)).GetAwaiter().GetResult();
    }

    private IReadOnlyList<int> CaptureCancelTimeOwnedProcessSet(TaskProcessRecord process)
    {
        var heartbeat = ProcessLogReader.ReadHeartbeat(process);
        var lineageDescendants = _getLineageDescendants(process);
        var conservativeRefusalCandidates = process.CompletionTrackedProcessIds
            .Concat(lineageDescendants)
            .Where(processId => processId > 0)
            .Distinct()
            .ToArray();
        if (!heartbeat.IsAvailable)
        {
            return conservativeRefusalCandidates
                .OrderBy(processId => processId)
                .ToArray();
        }

        var recordedIdentities = heartbeat.OwnedProcessIdentities
            .Concat(lineageDescendants.Select(_readProcessIdentity).OfType<SpawnProcessIdentity>())
            .Distinct()
            .ToArray();
        var candidates = heartbeat.OwnedProcessIds
            .Concat(heartbeat.ChildProcessId is > 0 ? [heartbeat.ChildProcessId.Value] : [])
            .Concat(heartbeat.ProcessId > 0 ? [heartbeat.ProcessId] : [])
            .Concat(lineageDescendants);
        return DispatchProcessIdentityEvidence.GetLiveRecordedOwnerProcessIds(
                candidates,
                recordedIdentities,
                _isProcessRunning,
                _readProcessIdentity)
            // This set is a cancellation refusal snapshot, not ownership authority.
            // Unknown launch-time/lineage identities therefore remain conservative
            // candidates until a positive dead-or-recycled observation excludes them.
            .Concat(conservativeRefusalCandidates)
            .Distinct()
            .OrderBy(processId => processId)
            .ToArray();
    }

    private TreeDeathConfirmation ConfirmTreeDead(TaskProcessRecord cancelled, IReadOnlyList<int> cancelTimeOwnedProcessSet)
    {
        if (!cancelled.WasCancelled || cancelled.CompletedAt is null)
            return new TreeDeathConfirmation(false, "cancelled process record missing terminal cancellation fields");

        var heartbeat = ProcessLogReader.ReadHeartbeat(cancelled, _utcNow());
        var observedPids = heartbeat.IsAvailable
            ? heartbeat.OwnedProcessIds
                .Concat(heartbeat.ChildProcessId is > 0 ? [heartbeat.ChildProcessId.Value] : [])
                .Concat(heartbeat.ProcessId > 0 ? [heartbeat.ProcessId] : [])
                .Where(processId => processId > 0)
                .Distinct()
                .OrderBy(processId => processId)
                .ToArray()
            : [];
        var identityBoundLive = heartbeat.IsAvailable
            ? DispatchProcessIdentityEvidence.GetLiveRecordedOwnerProcessIds(
                observedPids,
                heartbeat.OwnedProcessIdentities,
                _isProcessRunning,
                _readProcessIdentity)
            : [];
        var conservativeRefusalCandidates = cancelTimeOwnedProcessSet
            .Concat(_getLineageDescendants(cancelled))
            .Where(processId => processId > 0)
            .Distinct();
        var conservativeLive = conservativeRefusalCandidates
            .Where(_isProcessRunning)
            .Where(processId => DispatchProcessIdentityEvidence.ClassifyRecordedOwner(
                processId,
                heartbeat.OwnedProcessIdentities,
                _readProcessIdentity) != SpawnTrackedProcessStatus.DeadOrRecycled);
        var live = identityBoundLive
            .Concat(conservativeLive)
            .Distinct()
            .OrderBy(processId => processId)
            .ToArray();
        if (live.Length > 0)
        {
            return new TreeDeathConfirmation(false, $"owned pid(s) still alive: {string.Join(",", live)}");
        }

        if (!File.Exists(cancelled.ExitCodePath))
            return new TreeDeathConfirmation(false, $"exit artifact missing: {cancelled.ExitCodePath}");

        if (!heartbeat.IsAvailable)
            return new TreeDeathConfirmation(false, $"terminal heartbeat unavailable: {heartbeat.UnavailableReason ?? "unknown"} at {heartbeat.Path}");

        if (!IsTerminalHeartbeat(heartbeat))
            return new TreeDeathConfirmation(false, $"heartbeat not terminal: state={heartbeat.State} child_pid={heartbeat.ChildProcessId?.ToString() ?? "unknown"}");

        return new TreeDeathConfirmation(
            true,
            $"tree-dead pids=[{string.Join(",", observedPids)}] heartbeat_state={heartbeat.State} child_pid=null exit_artifact={cancelled.ExitCodePath} cancelled_at={cancelled.CompletedAt:u}; partial dispatch receipt consumed");
    }

    private static bool IsTerminalHeartbeat(DispatchHeartbeatStatus heartbeat) =>
        heartbeat.ChildProcessId is null &&
        (heartbeat.State.Equals("exited", StringComparison.OrdinalIgnoreCase) ||
         heartbeat.State.Equals("exiting", StringComparison.OrdinalIgnoreCase) ||
         heartbeat.State.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
         heartbeat.State.Equals("cancelled", StringComparison.OrdinalIgnoreCase));

    private static bool IntentMatchesCurrentRunningRound(ProgressiveReviewSteerIntent intent, TaskSpec task)
    {
        if (!string.Equals(intent.Role, AgentRole.Developer.ToString(), StringComparison.Ordinal))
            return false;

        return task.LastDispatch is { } dispatch &&
            string.Equals(
                intent.RoundKey,
                $"{intent.GoalId}|{intent.TaskId}|{dispatch.DispatchedAt.UtcTicks}",
                StringComparison.Ordinal);
    }

    private void EnsureTerminalCancelProofArtifacts(TaskProcessRecord cancelled, IReadOnlyList<int> cancelTimeOwnedProcessSet, DateTimeOffset now)
    {
        if (!_options.WriteTerminalCancelProofArtifacts)
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(cancelled.ExitCodePath) ?? _workspace.LogDirectory);
        if (!File.Exists(cancelled.ExitCodePath))
            File.WriteAllText(cancelled.ExitCodePath, "1", Encoding.UTF8);

        var heartbeat = ProcessLogReader.ReadHeartbeat(cancelled, now);
        var heartbeatPath = BackgroundDispatchRunner.GetHeartbeatPath(cancelled);
        Directory.CreateDirectory(Path.GetDirectoryName(heartbeatPath) ?? _workspace.LogDirectory);
        var recordedIdentities = (heartbeat.IsAvailable
                ? heartbeat.OwnedProcessIdentities
                : [])
            .Concat(cancelTimeOwnedProcessSet.Select(_readProcessIdentity).OfType<SpawnProcessIdentity>())
            .Distinct()
            .ToArray();
        var ownershipCandidates = cancelTimeOwnedProcessSet
            .Concat(heartbeat.IsAvailable ? heartbeat.OwnedProcessIds : [])
            .Concat(heartbeat.IsAvailable && heartbeat.ChildProcessId is > 0 ? [heartbeat.ChildProcessId.Value] : [])
            .Concat(heartbeat.IsAvailable && heartbeat.ProcessId > 0 ? [heartbeat.ProcessId] : []);
        var ownedPids = DispatchProcessIdentityEvidence.GetLiveRecordedOwnerProcessIds(
            ownershipCandidates,
            recordedIdentities,
            _isProcessRunning,
            _readProcessIdentity);
        if (heartbeat.IsAvailable && IsTerminalHeartbeat(heartbeat))
        {
            MergeTerminalHeartbeatIdentities(heartbeatPath, recordedIdentities);
            return;
        }

        var payload = new
        {
            pid = cancelled.ProcessId,
            childPid = (int?)null,
            ownedPids,
            ownedProcessIdentities = recordedIdentities,
            startedAt = cancelled.StartedAt.ToString("O"),
            lastObservedAt = now.ToString("O"),
            lastProgressAt = now.ToString("O"),
            state = "cancelled",
            stdoutBytes = SafeLength(cancelled.StandardOutputPath),
            stderrBytes = SafeLength(cancelled.StandardErrorPath),
            ownedCpuMs = cancelled.ResourceAccounting?.CpuMilliseconds ?? 0L,
            providerSessionId = (string?)null,
            worktreeHeadSha = (string?)null,
            dirtyStateHash = (string?)null,
            exitFileExists = true
        };
        var tmp = heartbeatPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(payload, HeartbeatJsonOptions), new UTF8Encoding(false));
        File.Move(tmp, heartbeatPath, overwrite: true);
    }

    private static void MergeTerminalHeartbeatIdentities(
        string heartbeatPath,
        IReadOnlyList<SpawnProcessIdentity> recordedIdentities)
    {
        var payload = JsonNode.Parse(File.ReadAllText(heartbeatPath)) as JsonObject ??
            throw new JsonException($"Terminal heartbeat is not a JSON object: {heartbeatPath}");
        payload["ownedProcessIdentities"] = JsonSerializer.SerializeToNode(recordedIdentities, HeartbeatJsonOptions);
        var tmp = heartbeatPath + ".tmp";
        File.WriteAllText(tmp, payload.ToJsonString(HeartbeatJsonOptions), new UTF8Encoding(false));
        File.Move(tmp, heartbeatPath, overwrite: true);
    }

    internal static IReadOnlyList<int> GetLiveLineageDescendants(
        TaskProcessRecord process,
        Func<int, DateTimeOffset, IReadOnlyList<int>>? listConservativeLineageDescendants = null) =>
        process.ProcessId > 0
            ? (listConservativeLineageDescendants ?? WorkerProcessJobs.ListConservativeDescendantProcessIdsForRefusal)(
                process.ProcessId,
                process.StartedAt)
            : [];

    private void RaiseAttention(ProgressiveReviewSteerIntent intent, string reason)
    {
        var subject = $"Progressive review steer attention: {Short(intent.GoalId)}";
        var body = $"""
Goal: {intent.GoalId}
Task: {intent.TaskId}
Glance: {intent.TriggerGlanceId}
Reason: {reason}
Evidence: {intent.MisdirectionEvidence}
""";
        _collaborationStore.RaiseAsync(
            CollaborationItemType.Decision,
            intent.GoalId,
            subject,
            body,
            $"progressive-review-steer:{intent.RoundKey}:{intent.Id}",
            CancellationToken.None).GetAwaiter().GetResult();
    }

    private string WriteGuidancePrompt(GoalId goalId, TaskId taskId, string workerName, string guidanceText)
    {
        Directory.CreateDirectory(_workspace.PromptDirectory);
        var path = Path.Combine(
            _workspace.PromptDirectory,
            $"{Short(goalId.Value)}-{Short(taskId.Value)}-{_utcNow():yyyyMMddHHmmssfffffff}-{Sanitize(workerName)}-steer.md");
        File.WriteAllText(path, guidanceText, new UTF8Encoding(false));
        return path;
    }

    private static string BuildWarmResumeCommand(TaskDispatchRecord dispatch)
    {
        var sessionId = dispatch.ProviderSessionId ?? throw new InvalidOperationException("Warm resume requires provider session id.");
        var model = string.IsNullOrWhiteSpace(dispatch.ModelName) ? string.Empty : $" --model {Quote(dispatch.ModelName)}";
        return dispatch.WorkerProviderKind switch
        {
            ProviderKind.OpenAICodexCli or ProviderKind.OpenAICodexLuna => BuildCodexResumeCommand(dispatch, model, sessionId),
            ProviderKind.AnthropicClaudeCli => $"claude{model} --permission-mode bypassPermissions -p --resume {Quote(sessionId)}",
            _ => throw new InvalidOperationException($"Progressive review steering supports codex and claude subscription lanes only; dispatch provider was {dispatch.WorkerProviderKind}.")
        };
    }

    private static string BuildCodexResumeCommand(TaskDispatchRecord dispatch, string model, string sessionId)
    {
        var reasoning = string.IsNullOrWhiteSpace(dispatch.ReasoningEffort)
            ? string.Empty
            : $" -c model_reasoning_effort={Quote(dispatch.ReasoningEffort)}";
        return $"codex exec --skip-git-repo-check{model}{reasoning} --sandbox workspace-write --cd {Quote(dispatch.WorkingDirectory)} resume {Quote(sessionId)} -";
    }

    internal static string? TryResolveHead(string worktree)
    {
        try
        {
            return GitRevisionReader.Shared.TryResolve(worktree, "HEAD", out var head) ? head : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool CapturedHeadIsAncestor(string worktree, string? capturedHead, string? currentHead)
    {
        if (string.IsNullOrWhiteSpace(capturedHead) || string.IsNullOrWhiteSpace(currentHead))
            return false;

        try
        {
            return GitCli.Run(worktree, "merge-base", "--is-ancestor", capturedHead, currentHead).ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private ProviderKind ResolveCurrentProviderKind(TaskSpec task)
    {
        var agent = ResolveAssignedAgent(task);
        var profileName = agent?.Subscription?.WorkerProfileName;
        if (!string.IsNullOrWhiteSpace(profileName))
        {
            try
            {
                return WorkerProviderCatalog.Default().ResolveProfile(profileName).Identity.Kind;
            }
            catch
            {
                return ProviderKind.Unknown;
            }
        }

        return ProviderKind.Unknown;
    }

    private string? ResolveCurrentModelName(Goal goal, TaskSpec task)
    {
        var agent = ResolveAssignedAgent(task);
        if (agent is null)
            return null;

        if (!string.IsNullOrWhiteSpace(agent.Subscription?.ModelAlias))
            return agent.Subscription.ModelAlias;

        var complexity = task.LastDispatch?.TaskComplexity ??
            TaskComplexityEstimator.Estimate(task.Description, goal.Objective, task.RequiredRole);
        return complexity == TaskComplexity.Complex && agent.ComplexModel is not null
            ? agent.ComplexModel.ModelName
            : agent.Model.ModelName;
    }

    private AgentDefinition? ResolveAssignedAgent(TaskSpec task)
    {
        if (task.AssignedAgentId is not null)
        {
            var assigned = _agents.FirstOrDefault(agent => agent.Id == task.AssignedAgentId);
            if (assigned is not null)
                return assigned;
        }

        return _agents.FirstOrDefault(agent => agent.Role == task.RequiredRole);
    }

    private static DateTimeOffset? LatestIntegrationChangeAfter(string eventsDirectory, GoalId goalId, DateTimeOffset cutoff)
    {
        var path = Path.Combine(eventsDirectory, $"{goalId.Value}.jsonl");
        if (!File.Exists(path))
            return null;

        DateTimeOffset? latest = null;
        foreach (var line in File.ReadLines(path))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var eventType = root.TryGetProperty("eventType", out var eventTypeProperty)
                    ? eventTypeProperty.GetString()
                    : null;
                if (!IsIntegrationChangeEvent(eventType, root))
                    continue;

                if (root.TryGetProperty("timestamp", out var timestampProperty) &&
                    timestampProperty.TryGetDateTimeOffset(out var timestamp) &&
                    timestamp > cutoff &&
                    (latest is null || timestamp > latest))
                {
                    latest = timestamp;
                }
            }
            catch (JsonException)
            {
            }
        }

        return latest;
    }

    private static bool IsIntegrationChangeEvent(string? eventType, JsonElement root)
    {
        if (string.Equals(eventType, "GoalLanded", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.Equals(eventType, "GoalEscalated", StringComparison.OrdinalIgnoreCase))
            return false;

        return root.TryGetProperty("source", out var source) &&
            source.ValueKind == JsonValueKind.String &&
            source.GetString()?.Contains("integration", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static InquiryAdmissionCheck BuildAcceptanceCriteriaHashCheck(Goal goal, TaskDispatchRecord originalDispatch)
    {
        if (goal.RefinedSpec is null)
            return Pass(InquiryAdmissionCheckKind.AcceptanceCriteriaHash, "goal has no refined acceptance criteria hash to compare");

        var currentCriteria = BuildEffectiveAcceptanceCriteriaSnapshot(goal);
        var currentHash = EffectiveAcceptanceCriteriaVersion.ComputeHash(
            goal.RefinedSpec,
            goal.EffectiveAcceptanceCriteriaCorrections);
        if (FindLatestValidAcceptanceCriteriaCaptureIndex(goal, currentHash) >= 0)
        {
            return Pass(
                InquiryAdmissionCheckKind.AcceptanceCriteriaHash,
                $"audited waiver re-captured effective acceptance criteria hash {currentHash[..16]}");
        }

        if (!TryReadText(originalDispatch.PromptPath, out var prompt))
            return Fail(InquiryAdmissionCheckKind.AcceptanceCriteriaHash, "spawn prompt unavailable; cannot compare acceptance criteria hash");

        if (prompt.Contains(currentHash, StringComparison.OrdinalIgnoreCase))
            return Pass(InquiryAdmissionCheckKind.AcceptanceCriteriaHash, $"acceptance criteria hash {currentHash[..16]} unchanged from spawn prompt");

        var spawnedCriteria = ExtractSpawnAcceptanceCriteria(prompt);
        return spawnedCriteria.SequenceEqual(currentCriteria, StringComparer.Ordinal)
            ? Pass(InquiryAdmissionCheckKind.AcceptanceCriteriaHash, $"acceptance criteria snapshot matches current hash {currentHash[..16]}")
            : Fail(InquiryAdmissionCheckKind.AcceptanceCriteriaHash, $"acceptance criteria snapshot differs from current hash {currentHash[..16]}");
    }

    private static IReadOnlyList<string> ExtractSpawnAcceptanceCriteria(string prompt)
    {
        var markerIndex = prompt.IndexOf("Acceptance criteria:", StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
            return [];

        var afterMarker = prompt[(markerIndex + "Acceptance criteria:".Length)..];
        var criteria = new List<string>();
        foreach (var rawLine in afterMarker.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                if (criteria.Count > 0)
                    break;

                continue;
            }

            if (criteria.Count > 0 && rawLine.Length > 0 && char.IsWhiteSpace(rawLine[0]))
                continue;

            if (line.StartsWith("## ", StringComparison.Ordinal) ||
                line.EndsWith(":", StringComparison.Ordinal))
            {
                break;
            }

            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                criteria.Add(line[2..].Trim());
                continue;
            }

            if (criteria.Count > 0)
                break;
        }

        return criteria;
    }

    private static IReadOnlyList<string> BuildEffectiveAcceptanceCriteriaSnapshot(Goal goal)
    {
        return EffectiveAcceptanceCriteriaVersion.BuildSnapshot(
            goal.RefinedSpec!,
            goal.EffectiveAcceptanceCriteriaCorrections);
    }

    private static EffectiveAcceptanceCriteriaCorrection? FindUncapturedCriteriaCorrection(
        Goal goal,
        DateTimeOffset dispatchedAt)
    {
        var corrections = goal.EffectiveAcceptanceCriteriaCorrections;
        var currentHash = goal.RefinedSpec is null
            ? null
            : EffectiveAcceptanceCriteriaVersion.ComputeHash(goal.RefinedSpec, corrections);
        var captureIndex = currentHash is null
            ? -1
            : FindLatestValidAcceptanceCriteriaCaptureIndex(goal, currentHash);

        if (captureIndex >= 0)
        {
            return captureIndex + 1 < corrections.Count ? corrections[captureIndex + 1] : null;
        }

        return corrections.FirstOrDefault(correction => correction.RecordedAt >= dispatchedAt);
    }

    private static int FindLatestValidAcceptanceCriteriaCaptureIndex(Goal goal, string currentHash)
    {
        for (var index = goal.EffectiveAcceptanceCriteriaCorrections.Count - 1; index >= 0; index--)
        {
            var correction = goal.EffectiveAcceptanceCriteriaCorrections[index];
            if (correction.IsWaiver &&
                (string.Equals(correction.CapturedAcceptanceCriteriaHash, currentHash, StringComparison.OrdinalIgnoreCase) ||
                    EffectiveAcceptanceCriteriaVersion.IsCapturedHashCurrent(
                        goal.RefinedSpec!,
                        goal.EffectiveAcceptanceCriteriaCorrections,
                        correction.CapturedAcceptanceCriteriaHash)))
            {
                return index;
            }
        }

        return -1;
    }

    private static InquiryAdmissionCheck BuildBranchMovementCheck(TaskDispatchRecord originalDispatch, string? currentHead, bool capturedHeadIsAncestor)
    {
        if (string.IsNullOrWhiteSpace(originalDispatch.WorktreeHeadSha) || string.IsNullOrWhiteSpace(currentHead))
            return Fail(InquiryAdmissionCheckKind.BranchHeadMovement, "branch movement cannot be compared without captured and current HEAD");

        return capturedHeadIsAncestor
            ? Pass(InquiryAdmissionCheckKind.BranchHeadMovement, $"captured branch HEAD {originalDispatch.WorktreeHeadSha} remains an ancestor of current HEAD {currentHead}")
            : Fail(InquiryAdmissionCheckKind.BranchHeadMovement, $"captured branch HEAD {originalDispatch.WorktreeHeadSha} is not an ancestor of current HEAD {currentHead}");
    }

    private static InquiryAdmissionCheck BuildMainIntegrationMovementCheck(DateTimeOffset? latestIntegrationChange, DateTimeOffset dispatchedAt)
    {
        return latestIntegrationChange is null || latestIntegrationChange <= dispatchedAt
            ? Pass(InquiryAdmissionCheckKind.MainIntegrationMovement, "no branch/main integration movement recorded after spawn")
            : Fail(InquiryAdmissionCheckKind.MainIntegrationMovement, $"branch/main integration movement recorded after spawn: {latestIntegrationChange:u}");
    }

    private static InquiryAdmissionCheck Pass(InquiryAdmissionCheckKind kind, string reason) =>
        new(kind, InquiryAdmissionCheckStatus.Passed, reason);

    private static InquiryAdmissionCheck Fail(InquiryAdmissionCheckKind kind, string reason) =>
        new(kind, InquiryAdmissionCheckStatus.Failed, reason);

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static int EstimateTokens(string text) => Math.Max(1, text.Length / 4);

    private static int? EstimateDispatchInputTokens(TaskDispatchRecord? dispatch)
    {
        if (dispatch is null)
            return null;

        if (TryReadText(dispatch.PromptPath, out var prompt))
            return EstimateTokens(prompt);

        if (dispatch.PromptCharacterCount is { } characters && characters > 0)
            return Math.Max(1, characters / 4);

        return EstimateTokens(dispatch.Command);
    }

    private static int EstimateProcessOutputTokens(TaskProcessRecord? process)
    {
        if (process is null)
            return 0;

        var bytes = SafeLength(process.StandardOutputPath) + SafeLength(process.StandardErrorPath);
        var heartbeat = ProcessLogReader.ReadHeartbeat(process);
        if (heartbeat.IsAvailable)
            bytes = Math.Max(bytes, heartbeat.StandardOutputBytes + heartbeat.StandardErrorBytes);

        return bytes <= 0 ? 0 : Math.Max(1, (int)Math.Min(int.MaxValue, bytes / 4));
    }

    private static long EstimateProcessWallMilliseconds(TaskProcessRecord? process, DateTimeOffset now)
    {
        if (process is null)
            return 0;

        var end = process.CompletedAt ?? now;
        return Math.Max(0, (long)(end - process.StartedAt).TotalMilliseconds);
    }

    private static long SafeLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0L;
        }
        catch
        {
            return 0L;
        }
    }

    private static bool TryReadText(string? path, out string text)
    {
        text = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            if (!File.Exists(path))
                return false;

            text = File.ReadAllText(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildAcceptanceSection(Goal goal, TaskSpec task, int limit)
    {
        var sections = new List<string>();
        if (goal.RefinedSpec?.AcceptanceCriteria is { Count: > 0 } criteria)
        {
            sections.Add("Current refined acceptance criteria:" + Environment.NewLine +
                string.Join(Environment.NewLine, criteria.Select(criterion => $"- {criterion.Trim()}")));
        }

        sections.Add("Task acceptance excerpt:" + Environment.NewLine +
            ExtractAcceptanceSection(task.Description, limit));
        return BoundBlock(string.Join(Environment.NewLine + Environment.NewLine, sections), limit);
    }

    private static string ExtractAcceptanceSection(string description, int limit)
    {
        var markers = new[] { "## Acceptance", "ACCEPTANCE", "Acceptance criteria:", "Acceptance Criteria:" };
        var start = markers
            .Select(marker => description.IndexOf(marker, StringComparison.OrdinalIgnoreCase))
            .Where(index => index >= 0)
            .DefaultIfEmpty(0)
            .Min();
        return BoundBlock(description[start..], limit);
    }

    private static IReadOnlyList<string> FormatCriteriaCorrectionOverlay(IReadOnlyList<EffectiveAcceptanceCriteriaCorrection> corrections)
    {
        return corrections
            .OrderByDescending(correction => correction.RecordedAt)
            .Select(correction =>
            {
                var source = correction.SourceTaskId is null
                    ? correction.SourceKind.ToString()
                    : $"{correction.SourceKind}:{correction.SourceTaskId.Value}";
                return correction.IsWaiver
                    ? $"criterion=\"{correction.SupersededCriterion}\"; status=waived; reason=\"{correction.WaiverReason}\"; actor={correction.Actor}; recordedAt={correction.RecordedAt:u}; source={source}"
                    : $"supersedes=\"{correction.SupersededCriterion}\"; correction=\"{correction.Correction}\"; actor={correction.Actor}; recordedAt={correction.RecordedAt:u}; source={source}";
            })
            .ToArray();
    }

    private IReadOnlyList<string> TryGetChangedFiles(string workingDirectory)
    {
        try
        {
            return GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(workingDirectory, _workspace.IntegrationBranch);
        }
        catch (Exception ex)
        {
            return [$"changed-files unavailable: {ProgressiveReviewGlanceCoordinator.BoundSingleLineForSteering(ex.Message, 200)}"];
        }
    }

    private static string TryReadDiff(string workingDirectory, string? baseCommit)
    {
        try
        {
            return ProgressiveReviewGlanceCoordinator.ReadDiff(workingDirectory, baseCommit);
        }
        catch (Exception ex)
        {
            return $"diff unavailable: {ProgressiveReviewGlanceCoordinator.BoundSingleLineForSteering(ex.Message, 300)}";
        }
    }

    private static string FormatBullets(IReadOnlyList<string> values) =>
        values.Count == 0
            ? "- none"
            : string.Join(Environment.NewLine, values.Select(value => $"- {value}"));

    private static string HashLines(IReadOnlyList<string> values) =>
        HashText(string.Join("\n", values.Select(value => value.Trim())));

    private static string BoundBlock(string text, int limit)
    {
        if (limit <= 0 || string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var normalized = text.Trim();
        return normalized.Length <= limit
            ? normalized
            : normalized[..limit] + $"{Environment.NewLine}[truncated]";
    }

    private sealed record ProgressiveReviewSteeringHashInputs(
        string GoalId,
        string TaskId,
        string Role,
        string SessionId,
        string WorktreeHeadSha,
        DateTimeOffset GlanceVerdictTimestamp,
        string AcceptanceCriteriaVersionHash,
        string CriteriaCorrectionOverlayVersionHash);

    private static string RewritePromptPath(string command, string? oldPromptPath, string newPromptPath)
    {
        if (string.IsNullOrWhiteSpace(oldPromptPath))
            return command;

        return command.Replace(Quote(oldPromptPath), Quote(newPromptPath), StringComparison.OrdinalIgnoreCase)
            .Replace(oldPromptPath, newPromptPath, StringComparison.OrdinalIgnoreCase);
    }

    private static string HashText(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Quote(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    private static string Short(string value) => value.Length <= 8 ? value : value[..8];

    private static string Sanitize(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-');
        return sb.ToString().Trim('-');
    }

    private sealed record TreeDeathConfirmation(bool Confirmed, string Proof);
}
