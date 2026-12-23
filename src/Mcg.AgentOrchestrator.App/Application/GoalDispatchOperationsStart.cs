using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.App.CostControl;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Application;

internal sealed class PreparedSubscriptionConfirmationRequiredException(string message)
    : InvalidOperationException(message);

/// <summary>
/// Worker-process start and retry admission for prepared dispatches. Same owner as preparation, so
/// the injected process probes govern both readiness reconciliation and start recovery.
/// </summary>
internal sealed partial class GoalDispatchOperations
{
    internal const string CrossGoalProviderQuotaReason = "cross-goal-provider-quota";

    public SubscriptionStartResult StartSubscriptionReadyTasks(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        IReadOnlyList<AgentDefinition> agents,
        WorkerProfileCatalog profiles,
        IModelProviderRegistry? providers = null,
        bool approveHighRiskOwnership = false,
        Action<AgentOrchestratorKernel, GoalId, TaskId, DispatchRecordCheckpointPhase>? checkpointBeforeWorkerStart = null,
        Func<GoalId, TaskId, InterruptedDispatchStateRead>? readCurrentInterruptedDispatchState = null,
        int? reviewAutoRetryStopRound = null,
        BackgroundDispatchRunner? runner = null,
        WorkerSandboxOptions? sandboxOptions = null,
        int? plannerSampleCount = null,
        ConductorAutonomyPolicy? conductorPolicy = null,
        Action<GoalSnapshot>? recordDurableGoalBaseline = null,
        IReadOnlySet<TaskId>? excludedTaskIds = null,
        bool? cascadeTesterCheapFirst = null,
        string? cascadeCheapModelAlias = null, bool? cascadeMechanicalReworkCheap = null,
        Func<string, bool>? commandExists = null,
        Func<ClaudeCliAuthState>? claudeAuthProbe = null,
        bool admitProviderBudgetProbe = false,
        Func<DateTimeOffset>? utcNow = null,
        ProviderAvailabilityResolver? providerAvailability = null,
        GoalDrainPolicy? drainPolicy = null,
        bool? paidPromptCostConfirmed = null,
        IReadOnlySet<string>? providersStartedInCrossGoalBatch = null)
    {
        var beforeCrossGoalStart = providersStartedInCrossGoalBatch is { Count: > 0 }
            ? kernel.ExportGoalSnapshot(goal.Id) : null;
        utcNow ??= () => DateTimeOffset.UtcNow;
        ReconcileExitedAssignedProcessRecords(kernel, workspace, goal);
        goal = kernel.GetGoal(goal.Id);
        var intentStore = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var intentAdmissions = goal.Tasks.ToDictionary(task => task.Id,
            task => intentStore.CaptureAdmission(goal.Id.Value, task.Id.Value,
                TaskGraphIdentity.Compute(goal), workspace.SqliteStatePath));
        var heldTaskIds = intentStore.ListHeldTaskIds(goal.Id.Value);
        foreach (var taskId in heldTaskIds)
        {
            var reference = intentAdmissions.GetValueOrDefault(new TaskId(taskId));
            if (reference is null) continue;
            intentStore.RecordSuppression(reference, $"selection:{goal.Id.Value}:{taskId}:{reference.Version}");
        }
        foreach (var task in goal.Tasks.Where(HasUncertainSoloCorrectionStart))
            kernel.RecordTaskNote(goal.Id, task.Id, "Solo correction start was durably claimed; reconciliation is required before another launch.");
        var (safeBatch, offlineAssignments, inventory, assignedBindings, omittedSeats) = ResolveSubscriptionStartSelection(
            goal, workspace, agents, profiles, approveHighRiskOwnership, heldTaskIds, excludedTaskIds, utcNow(),
            providerAvailability, (candidate, taskIds) =>
            {
                var repairs = OfflineAssignedAgentRedelegation.Apply(kernel, candidate, agents, taskIds);
                return (kernel.GetGoal(candidate.Id), repairs);
            });
        goal = kernel.GetGoal(goal.Id);
        IReadOnlyList<AgentDefinition> dispatchAgents = omittedSeats.Count == 0 ? inventory.Agents :
            [.. inventory.Agents, .. omittedSeats.Values.Where(seat => seat.Status == AgentStatus.Available)];
        EnsureRefinedForSelectedTasks(kernel, workspace, providers, goal, safeBatch.TaskIds);
        goal = kernel.GetGoal(goal.Id);
        EnsureDeveloperTestLaneReadiness(goal, workspace, safeBatch.TaskIds);
        var home = _resolveHome(workspace);
        var workerExecutionDirectory = GoalWorkerDirectory.Resolve(workspace, goal.Id);
        var sandbox = sandboxOptions ?? WorkerSandboxOptions.FromEnvironment();
        var cheapFirst = ResolveCascadeTesterCheapFirst(workspace, cascadeTesterCheapFirst, conductorPolicy);
        var cheapModel = ResolveCascadeCheapModelAlias(workspace, cascadeCheapModelAlias, conductorPolicy);
        var mechanicalReworkCheap = ResolveCascadeMechanicalReworkCheap(workspace, cascadeMechanicalReworkCheap, conductorPolicy);
        string ResolveProfile(Goal viewGoal, TaskSpec viewTask, AgentDefinition agent) =>
            omittedSeats.GetValueOrDefault(agent.Id)?.Status == AgentStatus.Offline
                ? WorkerProfileDispatcher.ResolveSubscriptionProfileName(agent)
                : WorkerProfileDispatcher.ResolveSubscriptionProfileName(agent, viewGoal, viewTask, profiles,
                    sandbox, commandExists, cheapFirst, cheapModel, mechanicalReworkCheap, claudeAuthProbe);
        WorkerSubscriptionPreflightResult Preflight(Goal viewGoal, TaskSpec viewTask, IEnumerable<Goal> holdScope)
        {
            var check = WorkerProfileDispatcher.PreflightSubscriptionTask(viewGoal, viewTask, dispatchAgents, profiles,
                workerExecutionDirectory, utcNow(),
                allowGitReference: sandbox.Enabled,
                commandExists: commandExists, claudeAuthProbe: claudeAuthProbe, sandboxOptions: sandbox,
                providerHoldScope: holdScope,
                cascadeTesterCheapFirst: cheapFirst, cascadeCheapModelAlias: cheapModel, cascadeMechanicalReworkCheap: mechanicalReworkCheap,
                orchestratorSkillDirectory: ResolveOrchestratorSkillDirectory(home), integrationBranch: workspace.IntegrationBranch,
                targetHome: WorkerTargetHomeFactory.For(home, workspace));
            if (drainPolicy is not null && check.Allowed && DrainBlockedProvider(drainPolicy, check.ProfileName,
                    dispatchAgents.FirstOrDefault(agent => agent.Id == viewTask.AssignedAgentId)?.Model.ProviderName) is { } blockedProvider)
                return check with { Allowed = false, Findings = [$"blocked: provider {blockedProvider} is not allowed by drain policy"] };
            return check;
        }
        if (admitProviderBudgetProbe)
            ProviderBudgetProbeAdmission.Apply(kernel, goal, safeBatch.TaskIds.Where(taskId =>
                kernel.GetTask(goal.Id, taskId).AssignedAgentId is not { } id ||
                omittedSeats.GetValueOrDefault(id)?.Status != AgentStatus.Offline).ToArray(), Preflight, utcNow());
        new ProviderHoldAgentSubstitution(kernel, assignedBindings, Preflight, utcNow, providerAvailability, ResolveProfile)
            .ApplyBatch(goal, safeBatch.TaskIds);
        AgentDefinition? GetAssigned(TaskSpec task) => dispatchAgents.FirstOrDefault(agent => agent.Id == task.AssignedAgentId)
            ?? (task.AssignedAgentId is { } id ? omittedSeats.GetValueOrDefault(id) : null);
        ProviderUnavailableHold? GetUnavailable(TaskId taskId)
        {
            var currentGoal = kernel.GetGoal(goal.Id);
            var task = kernel.GetTask(goal.Id, taskId);
            var assigned = GetAssigned(task);
            return providerAvailability is not null && assigned is not null
                ? providerAvailability.GetUnavailableForProfile(ResolveProfile(currentGoal, task, assigned)) : null;
        }
        var capabilityTaskIds = safeBatch.TaskIds.Where(taskId => GetUnavailable(taskId) is null);
        new ProviderCapabilityAgentSubstitution(kernel, agents, Preflight).ApplyBatch(kernel.GetGoal(goal.Id), capabilityTaskIds);
        goal = kernel.GetGoal(goal.Id);
        var taskIdsToPrepare = new HashSet<TaskId>();
        var dispatchBlocks = new List<ReadyBlockedDiagnostic>();
        var deferredProviderHolds = new List<(TaskSpec Task, ProviderUnavailableHold Hold)>();
        foreach (var taskId in safeBatch.TaskIds)
        {
            var task = kernel.GetTask(goal.Id, taskId);
            if (GetUnavailable(taskId) is { } hold)
            {
                if (beforeCrossGoalStart is null)
                    dispatchBlocks.Add(RecordProviderUnavailableBlock(kernel, goal, task, hold));
                else
                    deferredProviderHolds.Add((task, hold));
            }
            else if (drainPolicy is not null && GetAssigned(task) is { } assigned &&
                DrainBlockedProvider(drainPolicy, ResolveProfile(goal, task, assigned), assigned.Model.ProviderName) is { } blockedProvider)
            {
                dispatchBlocks.Add(DispatchReadinessRules.BuildReadyBlockedDiagnostic(goal, task, agents,
                    "drain-provider-not-allowed", [$"provider {blockedProvider} is not allowed by drain policy"]));
            }
            else
                taskIdsToPrepare.Add(taskId);
        }

        var retryReplayTasks = kernel.ExportGoalSnapshot(goal.Id).Tasks
            .Where(task => taskIdsToPrepare.Contains(new TaskId(task.Id)) && task.LatestRetryAt is not null)
            .ToDictionary(task => new TaskId(task.Id));
        var batch = WorkerProfileDispatcher.PrepareSubscriptionReadyBatch(
            kernel,
            goal,
            dispatchAgents,
            profiles,
            workspace.PromptDirectory,
            workerExecutionDirectory,
            utcNow(),
            taskIdsToPrepare,
            commandExists: commandExists,
            claudeAuthProbe: claudeAuthProbe,
            reviewAutoRetryStopRound: ResolveReviewAutoRetryStopRound(workspace, reviewAutoRetryStopRound, conductorPolicy),
            citedPriorEvidenceResolver: CreateCitedPriorEvidenceResolver(workspace),
            sandboxOptions: sandbox,
            plannerSampleCount: ResolvePlannerSampleCount(workspace, plannerSampleCount, conductorPolicy),
            cascadeTesterCheapFirst: cheapFirst,
            cascadeCheapModelAlias: cheapModel, cascadeMechanicalReworkCheap: mechanicalReworkCheap,
            orchestratorSkillDirectory: ResolveOrchestratorSkillDirectory(home), integrationBranch: workspace.IntegrationBranch,
            targetHome: WorkerTargetHomeFactory.For(home, workspace),
            deferredEvidenceResolver: CreateDeferredEvidenceResolver(workspace), backlogStorePath: workspace.BacklogStorePath, preparationFindingsResolver: CreateSelectorDiagnosticResolver(kernel, workspace), workerTools: CreateWorkerToolsInstaller(home),
            reducedDeveloperPackage: ResolveReducedDeveloperPackage(workspace, conductorPolicy));
        // The ready plan can omit cost estimates for a binding recovered or replaced during preparation.
        if (paidPromptCostConfirmed is false &&
            SubscriptionPromptCostGuard.GetConfirmationFailure(
                SubscriptionPromptCostGuard.EvaluatePreparedBatchStart(kernel.GetGoal(goal.Id), batch.Dispatches.Select(dispatch => dispatch.Task)),
                confirmed: false) is { } confirmationFailure)
        {
            throw new PreparedSubscriptionConfirmationRequiredException(confirmationFailure);
        }
        if (beforeCrossGoalStart is not null)
        {
            foreach (var prepared in batch.Dispatches)
            {
                var dispatch = prepared.Task.LastDispatch!;
                var provider = ResolveDispatchProvider(dispatch.WorkerName, dispatch.ProviderName);
                if (provider is null || !providersStartedInCrossGoalBatch!.Contains(provider))
                    continue;

                // The cross-goal plan admits whole goals. Defer this goal before any
                // admission or process start so its assigned tasks are ready for a later batch.
                kernel.ReplaceGoalWithSnapshot(beforeCrossGoalStart);
                goal = kernel.GetGoal(goal.Id);
                // Record holds after restoring the goal, using the bindings that were checked.
                var blocked = new List<ReadyBlockedDiagnostic>();
                foreach (var (task, hold) in deferredProviderHolds)
                    blocked.Add(RecordProviderUnavailableBlock(kernel, goal, task, hold));
                blocked.Add(new ReadyBlockedDiagnostic(goal.Id.Value[..8], TaskDisplayNumber.Resolve(goal, prepared.Task.Id),
                    prepared.Task.Id.Value, dispatch.WorkerName, CrossGoalProviderQuotaReason,
                    [$"provider {provider} already started a worker in this cross-goal batch"]));
                return new SubscriptionStartResult([], new ProcessBatchExecutionResult(
                    kernel.BuildProcessBatchPlan(goal.Id, ProcessBatchActionKind.StartDispatches), []), safeBatch.Plan, blocked);
            }
        }
        foreach (var (task, hold) in deferredProviderHolds)
            dispatchBlocks.Add(RecordProviderUnavailableBlock(kernel, goal, task, hold));
        foreach (var prepared in batch.Dispatches)
            intentStore.BindPreparedAdmission(intentAdmissions[prepared.Task.Id], prepared.Task.LastDispatch!.DispatchedAt);
        // Validate recovery authority before admission can hydrate a whole durable snapshot.
        // The runner repeats this guard immediately before launch to cover later state changes.
        var rejectedRecoveryIds = batch.Dispatches
            .Where(dispatch => BackgroundDispatchRunner.TryRejectInterruptedDispatchRecovery(
                kernel, goal.Id, dispatch.Task.Id, readCurrentInterruptedDispatchState))
            .Select(dispatch => dispatch.Task.Id)
            .ToHashSet();
        goal = kernel.GetGoal(goal.Id);
        var terminalRecoveryBlocks = goal.Status == GoalStatus.Active
            ? []
            : batch.Dispatches.Where(dispatch => !rejectedRecoveryIds.Contains(dispatch.Task.Id))
                .Select(dispatch => DispatchReadinessRules.BuildReadyBlockedDiagnostic(goal, dispatch.Task, agents,
                    "goal-not-active-after-recovery", [$"authoritative goal status is {goal.Status}"]))
                .ToArray();
        batch = batch with
        {
            Dispatches = batch.Dispatches.Where(dispatch =>
                !rejectedRecoveryIds.Contains(dispatch.Task.Id) && goal.Status == GoalStatus.Active).ToList(),
            Blocked = batch.Blocked.Concat(terminalRecoveryBlocks).ToArray()
        };
        var containsInterruptedDispatchRecovery = batch.Dispatches.Any(dispatch =>
            dispatch.Task.InterruptedDispatchRecoveryId is not null);

        var admittedTaskIds = new HashSet<TaskId>();
        var provisioningFailures = new List<DispatchProcessStartFailure>();
        foreach (var prepared in batch.Dispatches)
        {
            var currentTask = kernel.GetTask(goal.Id, prepared.Task.Id);
            if (currentTask.LastDispatch?.DispatchedAt != prepared.Task.LastDispatch?.DispatchedAt)
            {
                continue;
            }

            if (!GoalRepositoryDispatchProvisioning.TryProvision(kernel.GetGoal(goal.Id), currentTask, out var provisioningFailure))
            {
                provisioningFailures.Add(new(currentTask.Id, provisioningFailure));
                continue;
            }
            // Each paid reservation hydrates a whole goal. Preserve earlier admissions as well
            // as the mutations already accumulated before this batch.
            var checkpointCommitted = false;
            if (RequiresDurableAdmissionSnapshotReplacement(currentTask))
            {
                if (checkpointBeforeWorkerStart is null)
                    throw new InvalidOperationException(
                        $"Paid retry start requires a durable process checkpoint for task '{currentTask.Id}'.");
                checkpointBeforeWorkerStart(kernel, goal.Id, currentTask.Id, DispatchRecordCheckpointPhase.BeforeRetryAdmission);
                checkpointCommitted = true;
                goal = kernel.GetGoal(goal.Id);
                currentTask = kernel.GetTask(goal.Id, prepared.Task.Id);
                if (currentTask.LastDispatch?.DispatchedAt != prepared.Task.LastDispatch?.DispatchedAt)
                    continue;
            }
            var admission = AbortedDispatchStartRecovery.Admit(kernel, goal.Id, currentTask.Id, checkpointCommitted,
                () => EnsurePreparedRetryAdmission(
                kernel,
                workspace,
                goal.Id,
                currentTask,
                retryReplayTask: retryReplayTasks.GetValueOrDefault(prepared.Task.Id),
                recordDurableGoalBaseline: recordDurableGoalBaseline));
            if (admission.AllowsProcessStart)
                admittedTaskIds.Add(prepared.Task.Id);
        }
        if (!containsInterruptedDispatchRecovery &&
            checkpointBeforeWorkerStart is not null &&
            admittedTaskIds.Count > 0)
        {
            checkpointBeforeWorkerStart(
                kernel,
                goal.Id,
                batch.Dispatches.First(dispatch => admittedTaskIds.Contains(dispatch.Task.Id)).Task.Id,
                DispatchRecordCheckpointPhase.BeforeProcessStart);
        }

        goal = kernel.GetGoal(goal.Id);
        var processes = StartDispatches(
            kernel,
            workspace,
            goal,
            batch.Dispatches.Select(dispatch => dispatch.Task.Id)
                .Except(provisioningFailures.Select(failure => failure.TaskId)).ToHashSet(),
            refreshBeforeStart: false,
            dispatchAgents,
            profiles,
            providers,
            checkpointBeforeWorkerStart,
            readCurrentInterruptedDispatchState,
            runner: runner,
            sandboxOptions: sandboxOptions,
            admittedTaskIds: admittedTaskIds,
            recordDurableGoalBaseline: recordDurableGoalBaseline,
            providerAvailability: providerAvailability,
            drainPolicy: drainPolicy);
        return new SubscriptionStartResult(
            batch.Dispatches,
            processes with { RequeueSkippedCount = processes.RequeueSkippedCount + rejectedRecoveryIds.Count,
                StartFailures = (processes.StartFailures ?? []).Concat(provisioningFailures).ToArray() },
            safeBatch.Plan,
            OrderReadyBlockedDiagnostics(
                [.. batch.Blocked.Where(item => !inventory.Blocked.ContainsKey(new TaskId(item.TaskId))),
                 .. dispatchBlocks, .. offlineAssignments.Blocked, .. inventory.Blocked.Values,
                 .. (processes.StartRefusals ?? []).Select(refusal => refusal.ProviderHold).OfType<ReadyBlockedDiagnostic>()],
                safeBatch.Blocked));
    }

    private static string? DrainBlockedProvider(GoalDrainPolicy? policy, string profileName, string? fallbackProvider)
    {
        if (policy is null)
            return null;
        var provider = ResolveDispatchProvider(profileName, fallbackProvider);
        return policy.AllowsProvider(provider) ? null : provider ?? "unknown";
    }

    internal static string? ResolveDispatchProvider(string profileName, string? fallbackProvider) =>
        WorkerProviderCatalog.Default().TryResolveProfile(profileName, out var workerProvider)
            ? workerProvider.ProviderName : fallbackProvider;

    internal static ReadyBlockedDiagnostic RecordProviderUnavailableBlock(AgentOrchestratorKernel kernel, Goal goal,
        TaskSpec task, ProviderUnavailableHold hold)
    {
        var receipt = new ProviderUnavailableHoldReceipt(task.AssignedAgentId, hold.Provider, hold.ProfileName, hold.State,
            hold.ObservedAt, hold.Fix);
        if (!goal.Timeline.Any(evt => evt.TaskId == task.Id && evt.ProviderUnavailableHold == receipt))
        {
            var note = $"{ProviderUnavailableHold.ReasonCode}: {hold.Details}; receipt={hold.EvidenceReceipt}";
            kernel.RecordTaskNote(goal.Id, task.Id, note, correctionSource: CriteriaCorrectionSource.AgentIntent,
                providerUnavailableHold: receipt);
        }
        return new ReadyBlockedDiagnostic(goal.Id.Value[..8], TaskDisplayNumber.Resolve(goal, task.Id),
            task.Id.Value, hold.ProfileName, ProviderUnavailableHold.ReasonCode, [hold.Details]);
    }

    internal static IReadOnlyList<ReadyBlockedDiagnostic> OrderReadyBlockedDiagnostics(
        IReadOnlyList<ReadyBlockedDiagnostic> preflightBlocks,
        IReadOnlyList<ReadyBlockedDiagnostic> planExclusions) =>
        preflightBlocks.OrderBy(diagnostic => diagnostic.TaskNumber)
            .Concat(planExclusions)
            .ToList();

    public ProcessBatchExecutionResult StartDispatches(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        IReadOnlyList<AgentDefinition>? agents = null,
        WorkerProfileCatalog? profiles = null,
        IModelProviderRegistry? providers = null,
        bool refreshBeforeStart = true,
        Action<AgentOrchestratorKernel, GoalId, TaskId, DispatchRecordCheckpointPhase>? checkpointBeforeWorkerStart = null,
        Func<GoalId, TaskId, InterruptedDispatchStateRead>? readCurrentInterruptedDispatchState = null,
        int? reviewAutoRetryStopRound = null,
        BackgroundDispatchRunner? runner = null,
        WorkerSandboxOptions? sandboxOptions = null,
        ConductorAutonomyPolicy? conductorPolicy = null,
        Action<GoalSnapshot>? recordDurableGoalBaseline = null,
        bool? cascadeTesterCheapFirst = null,
        string? cascadeCheapModelAlias = null, bool? cascadeMechanicalReworkCheap = null,
        IReadOnlySet<TaskId>? taskIdsToStart = null,
        ProviderAvailabilityResolver? providerAvailability = null)
    {
        return StartDispatches(
            kernel,
            workspace,
            goal,
            taskIdsToStart,
            refreshBeforeStart,
            agents,
            profiles,
            providers,
            checkpointBeforeWorkerStart,
            readCurrentInterruptedDispatchState,
            reviewAutoRetryStopRound,
            runner,
            sandboxOptions,
            conductorPolicy,
            recordDurableGoalBaseline: recordDurableGoalBaseline,
            cascadeTesterCheapFirst: cascadeTesterCheapFirst, cascadeCheapModelAlias: cascadeCheapModelAlias,
            cascadeMechanicalReworkCheap: cascadeMechanicalReworkCheap, providerAvailability: providerAvailability);
    }

    private ProcessBatchExecutionResult StartDispatches(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        IReadOnlySet<TaskId>? taskIdsToStart,
        bool refreshBeforeStart,
        IReadOnlyList<AgentDefinition>? agents = null,
        WorkerProfileCatalog? profiles = null,
        IModelProviderRegistry? providers = null,
        Action<AgentOrchestratorKernel, GoalId, TaskId, DispatchRecordCheckpointPhase>? checkpointBeforeWorkerStart = null,
        Func<GoalId, TaskId, InterruptedDispatchStateRead>? readCurrentInterruptedDispatchState = null,
        int? reviewAutoRetryStopRound = null,
        BackgroundDispatchRunner? runner = null,
        WorkerSandboxOptions? sandboxOptions = null,
        ConductorAutonomyPolicy? conductorPolicy = null,
        IReadOnlySet<TaskId>? admittedTaskIds = null,
        Action<GoalSnapshot>? recordDurableGoalBaseline = null,
        bool? cascadeTesterCheapFirst = null,
        string? cascadeCheapModelAlias = null, bool? cascadeMechanicalReworkCheap = null,
        ProviderAvailabilityResolver? providerAvailability = null,
        GoalDrainPolicy? drainPolicy = null)
    {
        runner ??= OperatorCancelAwareDispatchRunner.ForWorkspace(workspace, completionBuildEvidence: null,
            conductorPolicy: conductorPolicy,
            launchGate: ProviderHoldDispatchLaunchGate.ForWorkspace(workspace, profiles, providerAvailability));
        var logRoot = workspace.LogDirectory;
        var intentStore = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, logRoot);
        var plan = kernel.BuildProcessBatchPlan(goal.Id, ProcessBatchActionKind.StartDispatches);
        var started = new List<TaskSpec>();
        var recoveryActions = new List<WorkerSandboxPrepRecoverableAction>();
        var startFailures = new List<DispatchProcessStartFailure>();
        var startRefusals = new List<DispatchProcessStartRefusal>();
        var requeueSkippedCount = 0;
        IReadOnlyList<AgentDefinition>? resolvedAgents = null;
        WorkerProfileCatalog? resolvedProfiles = null;

        foreach (var item in plan.Items.Where(item =>
            item.Status == ProcessBatchItemStatus.Ready &&
            (taskIdsToStart is null || taskIdsToStart.Contains(item.TaskId))))
        {
            goal = kernel.GetGoal(goal.Id);
            if (goal.Status != GoalStatus.Active)
            {
                startRefusals.Add(new DispatchProcessStartRefusal(item.TaskId,
                    $"Goal is {goal.Status}; no further dispatch may start."));
                continue;
            }
            var task = goal.Tasks.Single(task => task.Id == item.TaskId);
            if (HasUncertainSoloCorrectionStart(task))
            {
                startRefusals.Add(new DispatchProcessStartRefusal(task.Id,
                    "Solo correction start was durably claimed; reconciliation is required before another launch."));
                continue;
            }
            var laneBlocker = DeveloperTestLaneBlocker(goal, workspace, [task.Id]);
            if (laneBlocker is not null)
            {
                startRefusals.Add(new DispatchProcessStartRefusal(task.Id, laneBlocker));
                continue;
            }
            var intentAdmission = intentStore.GetPreparedAdmission(goal.Id.Value, task.Id.Value, task.LastDispatch!.DispatchedAt);
            var suppression = intentStore.RecordSuppression(intentAdmission,
                $"prepared:{goal.Id.Value}:{task.Id.Value}:{task.LastDispatch?.DispatchedAt:O}:{intentAdmission.Version}");
            if (suppression is not null)
            {
                kernel.DiscardUnstartedPreparedDispatch(goal.Id, task.Id, task.LastDispatch!.DispatchedAt,
                    $"TASK_INTENT_DISPATCH_SUPPRESSED goal={suppression.GoalId} task={suppression.TaskId} intent={suppression.IntentId} verb={suppression.Verb} task_version={suppression.TaskVersion}");
                startRefusals.Add(new DispatchProcessStartRefusal(task.Id, "Pending operator intent holds task dispatch admission."));
                continue;
            }
            var recoveringPreparedReservation = HasRecoverablePreparedReservation(task);
            if (RequiresRetiredPreparedDispatchRefresh(task) && !refreshBeforeStart)
            {
                startRefusals.Add(new DispatchProcessStartRefusal(task.Id,
                    "Retired OpenAI model in an unstarted dispatch requires preparation refresh before start."));
                continue;
            }
            var inventoryAssignment = InventoryModelAssignment.Parse(task.AssignedAgentId);
            var refreshAssignment = ShouldRefreshPreparedDispatchBeforeStart(task, refreshBeforeStart) ||
                inventoryAssignment is not null && (!PreparedDispatchMatchesAcknowledgedAssignment(task) ||
                    !InventoryAssignedDispatchAgents.MatchesPreparedBinding(task.LastDispatch, inventoryAssignment));
            if (refreshAssignment || inventoryAssignment is not null)
            {
                resolvedAgents ??= agents ?? AgentCatalogStore.Load(workspace.AgentCatalogPath).Agents;
                resolvedProfiles ??= profiles ?? WorkerProfileStore.Load(workspace.WorkerProfilePath);
                try
                {
                    if (refreshAssignment)
                    {
                        RefreshPreparedDispatchBeforeStart(
                            kernel, workspace, goal, task, resolvedAgents, resolvedProfiles,
                            providers, reviewAutoRetryStopRound, sandboxOptions, conductorPolicy: conductorPolicy,
                            cascadeTesterCheapFirst: cascadeTesterCheapFirst, cascadeCheapModelAlias: cascadeCheapModelAlias,
                            cascadeMechanicalReworkCheap: cascadeMechanicalReworkCheap,
                            providerAvailability: providerAvailability);
                    }
                    else
                    {
                        InventoryAssignedDispatchAgents.Resolve(workspace, task, resolvedProfiles);
                    }
                }
                catch (DispatchAssignmentHoldException ex)
                {
                    kernel.RecordTaskNote(goal.Id, task.Id, ex.Hold.Message);
                    startRefusals.Add(new DispatchProcessStartRefusal(task.Id, ex.Hold.Message, ex.Hold));
                    continue;
                }
                catch (ProviderUnavailableDispatchException ex)
                {
                    startRefusals.Add(new DispatchProcessStartRefusal(task.Id, ex.Message) { ProviderHold = ex.Diagnostic });
                    continue;
                }
            }

            if (!GoalRepositoryDispatchProvisioning.TryProvision(goal, task, out var provisioningFailure))
            {
                startFailures.Add(new DispatchProcessStartFailure(task.Id, provisioningFailure));
                continue;
            }
            RetryAdmissionResult? admission = null;
            if (admittedTaskIds is null || !admittedTaskIds.Contains(task.Id))
            {
                if (BackgroundDispatchRunner.TryRejectInterruptedDispatchRecovery(
                    kernel, goal.Id, task.Id, readCurrentInterruptedDispatchState))
                {
                    requeueSkippedCount++;
                    goal = kernel.GetGoal(goal.Id);
                    continue;
                }
                var checkpointCommitted = false;
                if (RequiresDurableAdmissionSnapshotReplacement(task))
                {
                    if (checkpointBeforeWorkerStart is null)
                        throw new InvalidOperationException(
                            $"Paid retry start requires a durable process checkpoint for task '{task.Id}'.");
                    checkpointBeforeWorkerStart(kernel, goal.Id, task.Id, DispatchRecordCheckpointPhase.BeforeRetryAdmission);
                    checkpointCommitted = true;
                    goal = kernel.GetGoal(goal.Id);
                    task = goal.Tasks.Single(candidate => candidate.Id == item.TaskId);
                }
                admission = AbortedDispatchStartRecovery.Admit(kernel, goal.Id, task.Id, checkpointCommitted,
                    () => EnsurePreparedRetryAdmission(
                    kernel,
                    workspace,
                    goal.Id,
                    task,
                    recoveringPreparedReservation,
                    recordDurableGoalBaseline: recordDurableGoalBaseline));
                goal = kernel.GetGoal(goal.Id);
                task = goal.Tasks.Single(candidate => candidate.Id == item.TaskId);
                if (!admission.AllowsProcessStart)
                {
                    var reason = kernel.BuildProcessBatchPlan(goal.Id, ProcessBatchActionKind.StartDispatches).Items
                        .Single(candidate => candidate.TaskId == task.Id).Reason;
                    startRefusals.Add(new DispatchProcessStartRefusal(task.Id, reason));
                    continue;
                }
            }


            // Durable admission can hydrate a different prepared command. Refuse an old unclaimed
            // attempt here rather than editing an authoritative receipt or command in place.
            task = kernel.GetTask(goal.Id, item.TaskId);
            intentAdmission = intentStore.GetPreparedAdmission(goal.Id.Value, task.Id.Value, task.LastDispatch!.DispatchedAt);
            if (RequiresRetiredPreparedDispatchRefresh(task))
            {
                startRefusals.Add(new DispatchProcessStartRefusal(task.Id,
                    "Retired OpenAI model in an unstarted dispatch requires preparation refresh before start."));
                continue;
            }
            // A retry can reuse or hydrate a reserved dispatch. Check the profile on the record
            // without rebuilding the command owned by that reservation.
            if (DrainBlockedProvider(drainPolicy, task.LastDispatch!.WorkerName, task.LastDispatch.ProviderName) is { } blockedProvider)
            {
                startRefusals.Add(new DispatchProcessStartRefusal(task.Id, $"provider {blockedProvider} is not allowed by drain policy"));
                continue;
            }
            if (providerAvailability?.GetUnavailableForProfile(task.LastDispatch!.WorkerName) is { } unavailable)
            {
                var hold = RecordProviderUnavailableBlock(kernel, goal, task, unavailable);
                startRefusals.Add(new DispatchProcessStartRefusal(task.Id, hold.ToLine()) { ProviderHold = hold });
                continue;
            }
            // Durable admission may hydrate the original reservation. Restore its deleted
            // inputs only after that hydration, retaining the exact attempt being started.
            var home = _resolveHome(workspace);
            WorkerProfileDispatcher.RestorePreparedContextIfMissing(kernel, kernel.GetGoal(goal.Id), task, workspace.IntegrationBranch,
                sandboxOptions, ResolveOrchestratorSkillDirectory(home), WorkerTargetHomeFactory.For(home, workspace),
                CreateCitedPriorEvidenceResolver(workspace), CreateDeferredEvidenceResolver(workspace),
                workspace.BacklogStorePath, CreateSelectorDiagnosticResolver(kernel, workspace));
            var startReceipt = admission?.Receipt ?? task.RetryAdmissionHistory.LastOrDefault(receipt =>
                receipt.LinkedDispatchAt == task.LastDispatch?.DispatchedAt &&
                receipt.Decision is RetryAdmissionDecision.Allowed or RetryAdmissionDecision.ResumedReservation);
            var requiresDurableStartClaim = RequiresDurableAdmissionSnapshotReplacement(task);
            if (requiresDurableStartClaim &&
                (startReceipt is null || string.IsNullOrWhiteSpace(startReceipt.ReservationOwnerId)))
            {
                throw new InvalidOperationException(
                    $"Paid retry start requires a durable retry-admission receipt for task '{task.Id}'.");
            }
            if (requiresDurableStartClaim && checkpointBeforeWorkerStart is null)
            {
                throw new InvalidOperationException(
                    $"Paid retry start requires a durable process checkpoint for task '{task.Id}'.");
            }

            Action<AgentOrchestratorKernel, GoalId, TaskId, DispatchRecordCheckpointPhase>? batchCheckpoint =
                checkpointBeforeWorkerStart is null
                    ? null
                    : (checkpointKernel, checkpointGoalId, checkpointTaskId, requestedPhase) =>
                    {
                        checkpointBeforeWorkerStart(
                            checkpointKernel,
                            checkpointGoalId,
                            checkpointTaskId,
                            requestedPhase);
                    };
            var startResult = runner.TryStartLatestDispatch(
                kernel,
                goal.Id,
                task.Id,
                logRoot,
                batchCheckpoint,
                readCurrentInterruptedDispatchState,
                sandboxOptions,
                !requiresDurableStartClaim ||
                    startReceipt is null ||
                    string.IsNullOrWhiteSpace(startReceipt.ReservationOwnerId)
                    ? null
                    : () =>
                    {
                        var claim = RetryAdmissionReservationStore.TryClaimStartSnapshotAsync(
                            workspace.SqliteStatePath,
                            goal.Id,
                            task.Id,
                            startReceipt.LinkedDispatchAt,
                            startReceipt.ReservationOwnerId,
                            DateTimeOffset.UtcNow)
                            .GetAwaiter()
                            .GetResult();
                        if (claim is null || !claim.Claimed)
                            return false;
                        kernel.ReplaceGoalWithSnapshot(claim.Snapshot);
                        recordDurableGoalBaseline?.Invoke(claim.Snapshot);
                        return true;
                    },
                !requiresDurableStartClaim ||
                    startReceipt is null ||
                    string.IsNullOrWhiteSpace(startReceipt.ReservationOwnerId)
                    ? null
                    : () =>
                    {
                        var confirmation = RetryAdmissionReservationStore.TryConfirmStartAsync(
                                workspace.SqliteStatePath,
                                goal.Id,
                                task.Id,
                                startReceipt.LinkedDispatchAt,
                                startReceipt.ReservationOwnerId,
                                DateTimeOffset.UtcNow)
                            .GetAwaiter()
                            .GetResult();
                        if (confirmation is null || !confirmation.Claimed)
                            return false;
                        kernel.ReplaceGoalWithSnapshot(confirmation.Snapshot);
                        recordDurableGoalBaseline?.Invoke(confirmation.Snapshot);
                        return true;
                    },
                taskIntentAdmission: intentAdmission);
            if (startResult.LaunchRefusal is { } refusal)
            {
                startRefusals.Add(new DispatchProcessStartRefusal(task.Id, refusal.Reason)
                {
                    ProviderHold = (refusal as ProviderHoldLaunchRefusal)?.Diagnostic
                });
                continue;
            }

            if (startResult.RecoveryAction is { } action)
            {
                recoveryActions.Add(action);
                continue;
            }

            if (startResult.RequeueSkipped)
            {
                requeueSkippedCount++;
                continue;
            }

            if (startResult.FailureReason is { } failureReason)
            {
                startFailures.Add(new DispatchProcessStartFailure(task.Id, failureReason));
                continue;
            }

            started.Add(kernel.GetTask(goal.Id, task.Id));
        }

        return new ProcessBatchExecutionResult(
            plan,
            started,
            recoveryActions,
            requeueSkippedCount,
            startFailures,
            StartRefusals: startRefusals);
    }

    private static RetryAdmissionResult EnsurePreparedRetryAdmission(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        GoalId goalId,
        TaskSpec task,
        bool reservationRecoveryConfirmed = false,
        TaskSnapshot? retryReplayTask = null,
        Action<GoalSnapshot>? recordDurableGoalBaseline = null)
    {
        var dispatch = task.LastDispatch ??
            throw new InvalidOperationException("Retry admission requires a prepared dispatch.");
        var fingerprint = dispatch.RetryContextFingerprint ??
            throw new InvalidOperationException("Prepared subscription dispatch is missing its retry-context fingerprint.");
        var recordedAt = kernel.UtcNow;
        var reservationOwnerId = Guid.NewGuid().ToString("n");
        var reservationLeaseExpiresAt = recordedAt.AddMinutes(1);
        reservationRecoveryConfirmed |= PreparedRetryReservation.FindBlockingOwner(task) is { } blockingOwner &&
            PreparedRetryReservation.IsExpiredUnstarted(task, blockingOwner, recordedAt);
        var retryMarkerAt = task.LatestRetryAt;
        if (task.LatestRetryAt is not null && dispatch.PaidRoute == PaidRouteClassification.Unknown)
        {
            throw new InvalidOperationException(
                $"Retry dispatch for task '{task.Id}' is missing an explicit paid-route classification.");
        }
        if (!RequiresDurableAdmissionSnapshotReplacement(task))
        {
            return kernel.RecordPreparedRetryAdmission(
                goalId,
                task.Id,
                fingerprint,
                dispatch.PaidRoute,
                recordedAt,
                RetryContextFingerprintFactory.GetOpenBlockingFindings(kernel.GetGoal(goalId)),
                reservationOwnerId,
                reservationLeaseExpiresAt,
                reservationRecoveryConfirmed);
        }

        var retryMessage = kernel.GetGoal(goalId).Timeline.LastOrDefault(evt =>
            evt.TaskId == task.Id &&
            evt.Kind == ProgressKind.TaskRetried &&
            evt.OccurredAt >= retryMarkerAt!.Value)?.Message ??
            throw new InvalidOperationException(
                $"Retry admission cannot persist task '{task.Id}' because its retry marker has no matching TaskRetried event.");

        var persisted = RetryAdmissionReservationStore.TryReserveAsync(
                workspace.SqliteStatePath,
                goalId,
                task.Id,
                fingerprint,
                dispatch.PaidRoute,
                task.PendingRetryCause,
                dispatch,
                recordedAt,
                reservationOwnerId,
                reservationLeaseExpiresAt,
                reservationRecoveryConfirmed,
                retryMarkerAt: retryMarkerAt,
                retryRoundKind: task.PendingRetryRoundKind,
                retryMessage: retryMessage,
                retryReplayTask: retryReplayTask)
            .GetAwaiter()
            .GetResult();
        if (persisted is not null)
        {
            var addedEvents = GoalEventsTimelineMirror.AddedEntries(kernel.GetGoal(goalId).Timeline, persisted.Snapshot.Timeline);
            kernel.ReplaceGoalStateWithSnapshot(persisted.Snapshot, persisted.HumanInputRequests ?? []);
            recordDurableGoalBaseline?.Invoke(persisted.Snapshot);
            GoalEventsTimelineMirror.AppendMissing(
                new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory, kernel: kernel, integrationBranch: workspace.IntegrationBranch),
                goalId, addedEvents, "retry-admission");
            return persisted.Admission;
        }

        throw new InvalidOperationException(
            $"Durable retry-admission reservation could not be created for goal '{goalId}' and task '{task.Id}'.");
    }

    internal static IReadOnlySet<TaskId> PreviewSubscriptionStartTaskIds(
        AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace, Goal goal,
        IReadOnlyList<AgentDefinition> agents, WorkerProfileCatalog profiles, bool approveHighRiskOwnership,
        DateTimeOffset now, ProviderAvailabilityResolver? providerAvailability)
    {
        var heldTaskIds = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory)
            .ListHeldTaskIds(goal.Id.Value);
        var (batch, _, _, _, _) = ResolveSubscriptionStartSelection(
            goal, workspace, agents, profiles, approveHighRiskOwnership, heldTaskIds, null, now, providerAvailability,
            (candidate, taskIds) =>
            {
                if (!candidate.Tasks.Any(task => taskIds.Contains(task.Id) && task.AssignedAgentId is { } agentId &&
                    !InventoryModelAssignment.IsInventoryId(agentId) &&
                    !agents.Any(agent => agent.Id == agentId && agent.Status == AgentStatus.Available)))
                    return (candidate, new(new HashSet<TaskId>(), []));

                // Preview offline repairs without changing the live task assignments or recording events.
                var preview = new AgentOrchestratorKernel();
                preview.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(candidate.Id));
                var repairs = OfflineAssignedAgentRedelegation.Apply(preview, preview.GetGoal(candidate.Id), agents, taskIds);
                return (preview.GetGoal(candidate.Id), repairs);
            });
        return batch.TaskIds;
    }

    private static (
        ParallelSafeBatchSelection Batch, OfflineAssignedAgentRedelegation.Result OfflineAssignments,
        InventoryDispatchBatch Inventory, IReadOnlyList<AgentDefinition> AssignedBindings,
        Dictionary<AgentId, AgentDefinition> OmittedSeats) ResolveSubscriptionStartSelection(
        Goal goal, OrchestratorWorkspace workspace, IReadOnlyList<AgentDefinition> agents, WorkerProfileCatalog profiles,
        bool approveHighRiskOwnership, IReadOnlySet<string> heldTaskIds, IReadOnlySet<TaskId>? excludedTaskIds,
        DateTimeOffset now, ProviderAvailabilityResolver? providerAvailability,
        Func<Goal, IReadOnlyList<TaskId>, (Goal Goal, OfflineAssignedAgentRedelegation.Result Repairs)> repairOfflineAssignments)
    {
        var excluded = heldTaskIds.Select(id => new TaskId(id))
            .Concat(goal.Tasks.Where(HasUncertainSoloCorrectionStart).Select(task => task.Id)).ToHashSet();
        if (excludedTaskIds is not null)
            excluded.UnionWith(excludedTaskIds);

        var offlineRepairCandidates = goal.Tasks.Where(task => DispatchReadinessRules.IsSubscriptionStartCandidate(task, now))
            // Cooldowns belong to guarded substitution, where preflight and provenance are available.
            .Where(task => !excluded.Contains(task.Id) && !WorkerProfileDispatcher.IsTaskRetryDeferred(task, now, out _))
            .Where(task => agents.FirstOrDefault(agent => agent.Id == task.AssignedAgentId) is not { } assigned ||
                !ProviderHoldAgentSubstitution.TryGetSubscriptionCooldown(goal, task, assigned, now, out _))
            .ToArray();
        var omittedSeats = new Dictionary<AgentId, AgentDefinition>();
        var omittedTaskIds = new HashSet<TaskId>();
        if (providerAvailability is not null)
        {
            foreach (var task in offlineRepairCandidates)
            {
                if (!DispatchReadinessRules.IsRefinementEligible(goal, task) ||
                    DispatchReadinessRules.BuildIncompleteEarlierStageDependencies(goal, task).Length != 0 ||
                    AssignedAgentResolver.ResolveOmittedDefaultSeat(goal, task, agents, providerAvailability, out var hold) is not { } seat)
                    continue;

                omittedTaskIds.Add(task.Id);
                omittedSeats.TryAdd(seat.Id, hold is null ? seat : seat with { Status = AgentStatus.Offline });
            }
        }
        var (selectionGoal, repairs) = repairOfflineAssignments(goal, offlineRepairCandidates.Select(task => task.Id)
            .Where(id => !omittedTaskIds.Contains(id)).ToArray());
        var inventory = InventoryAssignedDispatchAgents.ForBatch(workspace, selectionGoal, agents, profiles, excluded);
        excluded.UnionWith(repairs.ExcludedTaskIds);
        excluded.UnionWith(inventory.Blocked.Keys);
        // Recovered seats can serve their existing assignments. Keep them out of the substitution pool.
        IReadOnlyList<AgentDefinition> assignedBindings = omittedSeats.Count == 0 ? agents :
            [.. agents, .. omittedSeats.Values.Select(seat => seat with { Status = AgentStatus.Offline })];
        var batch = DispatchReadinessRules.SelectFirstParallelSafeAssignedBatch(
            selectionGoal, assignedBindings, approveHighRiskOwnership, excluded, now);
        return (batch, repairs, inventory, assignedBindings, omittedSeats);
    }

    internal static bool RequiresDurableAdmissionSnapshotReplacement(TaskSpec task) =>
        task.LatestRetryAt is not null &&
        (task.LastDispatch is { PaidRoute: PaidRouteClassification.Paid } || IsSoloCorrection(task));

    internal static bool IsSoloCorrection(TaskSpec task) => task.PendingRetryCause == RetryCause.NewTestFinding &&
        task.CriterionRetryFeedback.Any(line => line.StartsWith("ATTRIBUTED_FAILURE_ROUTE source=solo ", StringComparison.Ordinal));

    internal static bool HasUncertainSoloCorrectionStart(TaskSpec task) => IsSoloCorrection(task) &&
        task.Status is not (WorkTaskStatus.Completed or WorkTaskStatus.Cancelled) &&
        task.RetryAdmissionHistory.Any(receipt => receipt.LinkedDispatchAt == task.LastDispatch?.DispatchedAt &&
            receipt.WorkerStartClaimedAt is not null &&
            (receipt.WorkerStartedAt is null || task.LastProcess is null));

    private bool HasRecoverablePreparedReservation(TaskSpec task)
    {
        if (task.LastDispatch is not { } dispatch)
            return false;

        var receipt = task.RetryAdmissionHistory.LastOrDefault(candidate =>
            candidate.LinkedDispatchAt == dispatch.DispatchedAt &&
            candidate.WorkerStartedAt is null &&
            candidate.Decision is RetryAdmissionDecision.Allowed or RetryAdmissionDecision.ResumedReservation);
        if (receipt is null && PreparedRetryReservation.FindBlockingOwner(task) is { } owner)
            return owner.WorkerStartClaimedAt is null && owner.WorkerStartedAt is null;

        if (receipt is null || receipt.WorkerStartClaimedAt is null)
            return receipt is not null;

        if (task.LastProcess is not { } process || HasLiveTrackedProcess(process))
            return task.LastProcess is null;

        const string outputSuffix = ".out.log";
        if (!process.StandardOutputPath.EndsWith(outputSuffix, StringComparison.OrdinalIgnoreCase))
            return false;
        var startGatePath = process.StandardOutputPath[..^outputSuffix.Length] + ".start-gate";
        return !File.Exists(startGatePath);
    }

    /// <remarks>
    /// Instance rather than static because the recoverable-reservation check consults this
    /// instance's process-liveness probe.
    /// </remarks>
    internal bool ShouldRefreshPreparedDispatchBeforeStart(TaskSpec task, bool refreshBeforeStart)
    {
        if (HasRetiredPreparedModel(task))
            return refreshBeforeStart && RequiresRetiredPreparedDispatchRefresh(task);
        return refreshBeforeStart &&
            (!HasRecoverablePreparedReservation(task) || !PreparedDispatchMatchesAcknowledgedAssignment(task));
    }

    private static bool HasRetiredPreparedModel(TaskSpec task) =>
        !InventoryModelAssignment.IsInventoryId(task.AssignedAgentId) &&
        task.LastDispatch is { } dispatch &&
        EffectiveModelAssignment.Normalize(dispatch.ProviderName, dispatch.ModelName) != dispatch.ModelName;

    internal static bool RequiresRetiredPreparedDispatchRefresh(TaskSpec task) =>
        HasRetiredPreparedModel(task) && task.LastProcess is null &&
        !task.RetryAdmissionHistory.Any(receipt =>
            receipt.LinkedDispatchAt == task.LastDispatch!.DispatchedAt &&
            (receipt.WorkerStartClaimedAt is not null || receipt.WorkerStartedAt is not null));

    internal static string? PreparedDeveloperTestLaneBlocker(Goal goal, OrchestratorWorkspace workspace, TaskSpec task) =>
        DeveloperTestLaneBlocker(goal, workspace, [task.Id]);

    private static bool PreparedDispatchMatchesAcknowledgedAssignment(TaskSpec task) =>
        task.LastDispatch is { } preparedDispatch &&
        preparedDispatch.ConductorRoutingRevision == task.ConductorRoutingRevision &&
        (preparedDispatch.AssignedAgentId is not { Length: > 0 } preparedAgentId ||
         task.AssignedAgentId is { } assignedAgentId &&
         preparedAgentId.Equals(assignedAgentId.Value, StringComparison.OrdinalIgnoreCase));
}
