using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Application;

/// <summary>
/// Owns goal dispatch preparation, refresh and cancellation. This is a UI-free application
/// operation: it takes Core/Infrastructure inputs, returns Core/Infrastructure and application
/// results, and never reaches into presentation to perform work.
/// </summary>
/// <remarks>
/// The process-liveness and process-identity probes are constructor-injected into readonly instance
/// fields. Two instances therefore cannot observe or mutate each other's probes, which is what lets
/// concurrent conductor dispatches and concurrent tests run without a shared override.
/// </remarks>
internal sealed partial class GoalDispatchOperations
{
    internal static InvalidOperationException SpecRefinementPendingException(
        string message, OrchestratorStateOutboxStatus status)
    {
        var exception = new InvalidOperationException(message);
        exception.Data[DispatchStartOutcome.HoldOwnerDataKey] = status is
            OrchestratorStateOutboxStatus.Pending or OrchestratorStateOutboxStatus.Processing
                ? ConductorHoldOwner.DurableOutbox : ConductorHoldOwner.None;
        return exception;
    }

    private readonly Func<int, bool> _isProcessRunning;
    private readonly Func<int, SpawnProcessIdentity?> _readProcessIdentity;
    private readonly Func<OrchestratorWorkspace, OrchestratorHome> _resolveHome;
    private readonly Func<OrchestratorWorkspace, GoalId, string> _resolveWorkerDirectory;

    public GoalDispatchOperations(
        Func<int, bool>? isProcessRunning = null,
        Func<int, SpawnProcessIdentity?>? readProcessIdentity = null,
        Func<OrchestratorWorkspace, OrchestratorHome>? resolveHome = null,
        Func<OrchestratorWorkspace, GoalId, string>? resolveWorkerDirectory = null)
    {
        _isProcessRunning = isProcessRunning ?? IsProcessRunning;
        _readProcessIdentity = readProcessIdentity ?? DispatchProcessIdentityEvidence.ReadCurrent;
        _resolveHome = resolveHome ?? (workspace => OrchestratorHome.ResolveForLaunch(workspace.ExecutionDirectory));
        _resolveWorkerDirectory = resolveWorkerDirectory ?? GoalWorkerDirectory.Resolve;
    }

    public IReadOnlyList<WorkerProfileDispatchResult> ProfileDispatchReadyTasks(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        WorkerProfile profile,
        IReadOnlyList<AgentDefinition>? agents = null,
        IModelProviderRegistry? providers = null)
    {
        var results = new List<WorkerProfileDispatchResult>();
        var assigned = goal.Tasks.Where(task => task.Status == WorkTaskStatus.Assigned).ToList();
        if (assigned.Count > 0 &&
            GoalRefinementWorkCoordinator.HasPendingWork(goal) &&
            assigned.All(task => task.RequiredRole != AgentRole.Researcher))
        {
            EnsureRefinedForSpecConsumer(kernel, workspace, providers, goal);
        }

        foreach (var task in assigned.Where(task => DispatchReadinessRules.IsRefinementEligible(goal, task)))
        {
            results.Add(ProfileDispatchTask(kernel, workspace, goal, task, profile, agents));
        }

        return results;
    }

    public WorkerProfileDispatchResult ProfileDispatchTask(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        TaskSpec task,
        WorkerProfile profile,
        IReadOnlyList<AgentDefinition>? agents = null,
        IModelProviderRegistry? providers = null,
        bool allowPendingRecordedDispatchRefresh = false,
        int? reviewAutoRetryStopRound = null,
        WorkerSandboxOptions? sandboxOptions = null,
        int? plannerSampleCount = null,
        ConductorAutonomyPolicy? conductorPolicy = null,
        bool? cascadeTesterCheapFirst = null,
        string? cascadeCheapModelAlias = null,
        WorkerProfileCatalog? subscriptionProfiles = null, bool? cascadeMechanicalReworkCheap = null,
        ProviderAvailabilityResolver? providerAvailability = null)
    {
        if (InventoryModelAssignment.IsInventoryId(task.AssignedAgentId))
        {
            var inventoryAgent = InventoryAssignedDispatchAgents.Resolve(workspace, task,
                subscriptionProfiles ?? WorkerProfileStore.Load(workspace.WorkerProfilePath))!;
            if (!ModelInventory.Same(inventoryAgent.Subscription!.WorkerProfileName, profile.Name))
                throw AssignmentHold(DispatchAssignmentHoldCode.InventoryAssignmentIneligible, task,
                    $"Inventory assignment '{inventoryAgent.Name}' requires profile '{inventoryAgent.Subscription.WorkerProfileName}'.",
                    inventoryAgent.Id.Value, inventoryAgent.Subscription.WorkerProfileName);
            agents = [inventoryAgent];
        }

        var intentStore = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var intentAdmission = intentStore.CaptureAdmission(goal.Id.Value, task.Id.Value,
            TaskGraphIdentity.Compute(goal), workspace.SqliteStatePath);
        EnsureRefinedForTask(kernel, workspace, providers, goal, task);
        EnsureDeveloperTestLaneReadiness(kernel.GetGoal(goal.Id), workspace, [task.Id]);
        if (providerAvailability?.GetUnavailableForProfile(profile.Name) is { } unavailable)
            throw new ProviderUnavailableDispatchException(RecordProviderUnavailableBlock(kernel, goal, task, unavailable));
        var subscriptionMetadata = TryBuildProfileSubscriptionMetadata(goal, task, profile, agents,
            subscriptionProfiles, ResolveCascadeTesterCheapFirst(workspace, cascadeTesterCheapFirst, conductorPolicy),
            ResolveCascadeCheapModelAlias(workspace, cascadeCheapModelAlias, conductorPolicy), cascadeMechanicalReworkCheap: ResolveCascadeMechanicalReworkCheap(workspace, cascadeMechanicalReworkCheap, conductorPolicy));
        var home = _resolveHome(workspace);
        var prepared = WorkerProfileDispatcher.PrepareTask(
            kernel,
            goal,
            task,
            profile,
            workspace.PromptDirectory,
            GoalWorkerDirectory.Resolve(workspace, goal.Id),
            DateTimeOffset.UtcNow,
            variables: subscriptionMetadata?.Variables,
            providerName: subscriptionMetadata?.ProviderName,
            modelName: subscriptionMetadata?.ModelName,
            reasoningEffort: subscriptionMetadata?.ReasoningEffort,
            taskComplexity: subscriptionMetadata?.Complexity,
            usesComplexModel: false,
            reasoningEffortReason: subscriptionMetadata?.ReasoningEffortReason,
            dispatchLane: subscriptionMetadata?.DispatchLane,
            modelSelectionReason: subscriptionMetadata?.ModelSelectionReason,
            preflightFindings: null,
            allowPendingRecordedDispatchRefresh: allowPendingRecordedDispatchRefresh,
            reviewRetryCap: task.RequiredRole == AgentRole.Reviewer
                ? ReviewRetryCapReceipt.Create(
                    goal,
                    ResolveReviewAutoRetryStopRound(workspace, reviewAutoRetryStopRound))
                : null,
            citedPriorEvidenceResolver: CreateCitedPriorEvidenceResolver(workspace),
            sandboxOptions: sandboxOptions,
            plannerSampleCount: ResolvePlannerSampleCount(workspace, plannerSampleCount),
            paidRoute: subscriptionMetadata?.PaidRoute ?? PaidRouteClassification.Unknown,
            shadowRecorder: DispatchShadowRecorder.Default,
            orchestratorSkillDirectory: ResolveOrchestratorSkillDirectory(home), integrationBranch: workspace.IntegrationBranch,
            targetHome: WorkerTargetHomeFactory.For(home, workspace),
            deferredEvidenceResolver: CreateDeferredEvidenceResolver(workspace), backlogStorePath: workspace.BacklogStorePath, preparationFindingsResolver: CreateSelectorDiagnosticResolver(kernel, workspace), workerTools: CreateWorkerToolsInstaller(home),
            reducedDeveloperPackage: ResolveReducedDeveloperPackage(workspace, conductorPolicy));
        intentStore.BindPreparedAdmission(intentAdmission, prepared.Task.LastDispatch!.DispatchedAt);
        return prepared;
    }

    public WorkerProfileDispatchResult RefreshPreparedDispatchBeforeStart(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        TaskSpec task,
        IReadOnlyList<AgentDefinition>? agents = null,
        WorkerProfileCatalog? profiles = null,
        IModelProviderRegistry? providers = null,
        int? reviewAutoRetryStopRound = null,
        WorkerSandboxOptions? sandboxOptions = null,
        int? plannerSampleCount = null,
        ConductorAutonomyPolicy? conductorPolicy = null,
        bool? cascadeTesterCheapFirst = null,
        string? cascadeCheapModelAlias = null, bool? cascadeMechanicalReworkCheap = null,
        ProviderAvailabilityResolver? providerAvailability = null)
    {
        var lastDispatch = task.LastDispatch
            ?? throw new InvalidOperationException($"Task '{task.Id}' has no dispatch to refresh before start.");
        if (task.LastProcess is not null)
        {
            throw new InvalidOperationException($"Task '{task.Id}' already has a dispatch process record; refresh, cancel, or retry before starting it again.");
        }

        var resolvedAgents = agents ?? AgentCatalogStore.Load(workspace.AgentCatalogPath).Agents;
        var resolvedProfiles = profiles ?? WorkerProfileStore.Load(workspace.WorkerProfilePath);
        var inventoryAgent = InventoryAssignedDispatchAgents.Resolve(workspace, task, resolvedProfiles);
        var checkAvailability = providerAvailability is not null &&
            task.Status is (WorkTaskStatus.Assigned or WorkTaskStatus.Running) &&
            task.LastVerification?.Succeeded is not true;
        ProviderUnavailableHold? omittedHold = null;
        if (inventoryAgent is null && checkAvailability &&
            AssignedAgentResolver.ResolveOmittedDefaultSeat(goal, task, resolvedAgents, providerAvailability, out omittedHold) is { } omittedSeat)
            resolvedAgents = [.. resolvedAgents, omittedSeat];

        AgentDefinition assignedAgent;
        try
        {
            assignedAgent = inventoryAgent ?? AssignedAgentResolver.Resolve(task, resolvedAgents);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            throw AssignmentHold(
                DispatchAssignmentHoldCode.AgentNotFound,
                task,
                ex.Message,
                task.AssignedAgentId?.Value);
        }

        if (assignedAgent.Status != AgentStatus.Available)
        {
            throw AssignmentHold(
                DispatchAssignmentHoldCode.AgentUnavailable,
                task,
                $"Assigned agent '{assignedAgent.Id.Value}' is {assignedAgent.Status}; only Available agents may start a dispatch.",
                assignedAgent.Id.Value);
        }

        if (assignedAgent.Role != task.RequiredRole)
        {
            throw AssignmentHold(
                DispatchAssignmentHoldCode.RoleMismatch,
                task,
                $"Assigned agent '{assignedAgent.Id.Value}' has role {assignedAgent.Role}; task requires {task.RequiredRole}.",
                assignedAgent.Id.Value);
        }

        WorkerProfile profile;
        if (AgentExecutionPolicies.AllowsSubscription(assignedAgent.ExecutionPolicy))
        {
            var cheapFirst = ResolveCascadeTesterCheapFirst(workspace, cascadeTesterCheapFirst, conductorPolicy);
            var cheapModel = ResolveCascadeCheapModelAlias(workspace, cascadeCheapModelAlias, conductorPolicy);
            var mechanicalReworkCheap = ResolveCascadeMechanicalReworkCheap(workspace, cascadeMechanicalReworkCheap, conductorPolicy);

            WorkerProfile ResolveSubscriptionProfile(AgentDefinition agent)
            {
                try
                {
                    var profileName = WorkerProfileDispatcher.ResolveSubscriptionProfileName(agent, goal, task, resolvedProfiles,
                        sandboxOptions: sandboxOptions, cascadeTesterCheapFirst: cheapFirst,
                        cascadeCheapModelAlias: cheapModel, cascadeMechanicalReworkCheap: mechanicalReworkCheap);
                    return resolvedProfiles.GetRequired(profileName);
                }
                catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
                {
                    throw AssignmentHold(DispatchAssignmentHoldCode.ProfileUnavailable, task,
                        $"Assigned agent '{agent.Id.Value}' has no available subscription profile: {ex.Message}",
                        agent.Id.Value, agent.Subscription?.WorkerProfileName);
                }
            }

            profile = ResolveSubscriptionProfile(assignedAgent);
            if (providerAvailability is not null && checkAvailability &&
                (omittedHold ?? providerAvailability.GetUnavailable(assignedAgent, profile.Name)) is { } unavailable)
            {
                if (inventoryAgent is null)
                {
                    var home = _resolveHome(workspace);
                    var workingDirectory = GoalWorkerDirectory.Resolve(workspace, goal.Id);
                    var sandbox = sandboxOptions ?? WorkerSandboxOptions.FromEnvironment();
                    var skillDirectory = ResolveOrchestratorSkillDirectory(home);
                    var targetHome = WorkerTargetHomeFactory.For(home, workspace);
                    var substitution = new ProviderHoldAgentSubstitution(kernel, resolvedAgents, (viewGoal, viewTask, holdScope) =>
                        WorkerProfileDispatcher.PreflightSubscriptionTask(viewGoal, viewTask, resolvedAgents, resolvedProfiles,
                            workingDirectory, DateTimeOffset.UtcNow, allowGitReference: sandbox.Enabled, sandboxOptions: sandbox,
                            providerHoldScope: holdScope, cascadeTesterCheapFirst: cheapFirst, cascadeCheapModelAlias: cheapModel,
                            cascadeMechanicalReworkCheap: mechanicalReworkCheap, orchestratorSkillDirectory: skillDirectory,
                            integrationBranch: workspace.IntegrationBranch, targetHome: targetHome), availability: providerAvailability);
                    substitution.ApplyPreparedUnavailable(goal, task.Id, unavailable);
                    goal = kernel.GetGoal(goal.Id);
                    task = kernel.GetTask(goal.Id, task.Id);
                }

                if (task.AssignedAgentId == assignedAgent.Id)
                    throw new ProviderUnavailableDispatchException(RecordProviderUnavailableBlock(kernel, goal, task, unavailable));

                assignedAgent = AssignedAgentResolver.Resolve(task, resolvedAgents);
                profile = ResolveSubscriptionProfile(assignedAgent);
                if (providerAvailability.GetUnavailable(assignedAgent, profile.Name) is { } replacementUnavailable)
                    throw new ProviderUnavailableDispatchException(RecordProviderUnavailableBlock(kernel, goal, task, replacementUnavailable));
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(lastDispatch.AssignedAgentId) ||
                !lastDispatch.AssignedAgentId.Equals(assignedAgent.Id.Value, StringComparison.OrdinalIgnoreCase))
            {
                var preparedAgent = string.IsNullOrWhiteSpace(lastDispatch.AssignedAgentId)
                    ? "an unrecorded legacy assignment"
                    : $"agent '{lastDispatch.AssignedAgentId}'";
                throw AssignmentHold(
                    DispatchAssignmentHoldCode.HarnessRebindUnsupported,
                    task,
                    $"Prepared harness '{lastDispatch.WorkerName}' belongs to {preparedAgent}, but the acknowledged assignment is API-only agent '{assignedAgent.Id.Value}'.",
                    assignedAgent.Id.Value,
                    lastDispatch.WorkerName);
            }

            try
            {
                profile = resolvedProfiles.GetRequired(lastDispatch.WorkerName);
            }
            catch (KeyNotFoundException ex)
            {
                throw AssignmentHold(
                    DispatchAssignmentHoldCode.ProfileUnavailable,
                    task,
                    ex.Message,
                    assignedAgent.Id.Value,
                    lastDispatch.WorkerName);
            }

            if (checkAvailability && providerAvailability?.GetUnavailableForProfile(profile.Name) is { } unavailable)
                throw new ProviderUnavailableDispatchException(RecordProviderUnavailableBlock(kernel, goal, task, unavailable));
        }

        return ProfileDispatchTask(
            kernel,
            workspace,
            goal,
            task,
            profile,
            resolvedAgents,
            providers,
            allowPendingRecordedDispatchRefresh: true,
            reviewAutoRetryStopRound: ResolveReviewAutoRetryStopRound(workspace, reviewAutoRetryStopRound, conductorPolicy),
            sandboxOptions: sandboxOptions,
            plannerSampleCount: ResolvePlannerSampleCount(workspace, plannerSampleCount, conductorPolicy),
            conductorPolicy: conductorPolicy, cascadeTesterCheapFirst: cascadeTesterCheapFirst,
            cascadeCheapModelAlias: cascadeCheapModelAlias, subscriptionProfiles: resolvedProfiles, cascadeMechanicalReworkCheap: cascadeMechanicalReworkCheap);
    }

    private static DispatchAssignmentHoldException AssignmentHold(
        DispatchAssignmentHoldCode code,
        TaskSpec task,
        string detail,
        string? assignedAgentId = null,
        string? workerProfileName = null)
    {
        var message = $"DISPATCH_ASSIGNMENT_HOLD code={code} task={task.Id.Value} detail={detail}";
        return new DispatchAssignmentHoldException(new DispatchAssignmentHold(
            code,
            message,
            assignedAgentId,
            workerProfileName));
    }

    public (IReadOnlyList<WorkerProfileDispatchResult> Refreshed, IReadOnlyList<ReadyBlockedDiagnostic> BlockedDiagnostics)
        RefreshPreparedDispatchesBeforeStart(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        IReadOnlyList<AgentDefinition>? agents = null,
        WorkerProfileCatalog? profiles = null,
        IModelProviderRegistry? providers = null,
        int? reviewAutoRetryStopRound = null,
        WorkerSandboxOptions? sandboxOptions = null,
        int? plannerSampleCount = null,
        ConductorAutonomyPolicy? conductorPolicy = null,
        bool? cascadeTesterCheapFirst = null,
        string? cascadeCheapModelAlias = null, bool? cascadeMechanicalReworkCheap = null,
        ProviderAvailabilityResolver? providerAvailability = null)
    {
        var plan = kernel.BuildProcessBatchPlan(goal.Id, ProcessBatchActionKind.StartDispatches);
        var resolvedAgents = agents ?? AgentCatalogStore.Load(workspace.AgentCatalogPath).Agents;
        var resolvedProfiles = profiles ?? WorkerProfileStore.Load(workspace.WorkerProfilePath);
        var refreshed = new List<WorkerProfileDispatchResult>();
        var blockedDiagnostics = new List<ReadyBlockedDiagnostic>();

        foreach (var item in plan.Items.Where(item => item.Status == ProcessBatchItemStatus.Ready))
        {
            goal = kernel.GetGoal(goal.Id);
            var task = goal.Tasks.Single(task => task.Id == item.TaskId);
            try
            {
                var dispatch = RefreshPreparedDispatchBeforeStart(
                    kernel, workspace, goal, task, resolvedAgents, resolvedProfiles, providers,
                    reviewAutoRetryStopRound, sandboxOptions, plannerSampleCount, conductorPolicy,
                    cascadeTesterCheapFirst, cascadeCheapModelAlias, cascadeMechanicalReworkCheap, providerAvailability);
                refreshed.Add(dispatch);
            }
            catch (ProviderUnavailableDispatchException hold)
            {
                blockedDiagnostics.Add(hold.Diagnostic);
            }
        }

        return (refreshed, blockedDiagnostics);
    }

    private static ProfileSubscriptionMetadata? TryBuildProfileSubscriptionMetadata(
        Goal goal,
        TaskSpec task,
        WorkerProfile profile,
        IReadOnlyList<AgentDefinition>? agents,
        WorkerProfileCatalog? subscriptionProfiles, bool cascadeTesterCheapFirst, string cascadeCheapModelAlias, bool cascadeMechanicalReworkCheap)
    {
        if (agents is null)
        {
            return null;
        }

        AgentDefinition agent;
        try
        {
            agent = AssignedAgentResolver.Resolve(task, agents);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }

        if (!AgentExecutionPolicies.AllowsSubscription(agent.ExecutionPolicy))
        {
            return null;
        }

        var profiles = subscriptionProfiles ?? new WorkerProfileCatalog([profile]);
        string profileName;
        try
        {
            profileName = WorkerProfileDispatcher.ResolveSubscriptionProfileName(agent, goal, task, profiles,
                cascadeTesterCheapFirst: cascadeTesterCheapFirst, cascadeCheapModelAlias: cascadeCheapModelAlias, cascadeMechanicalReworkCheap: cascadeMechanicalReworkCheap);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        if (!profile.Name.Equals(profileName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var variables = WorkerProfileDispatcher.BuildSubscriptionTemplateVariables(agent, goal, task, profiles,
            cascadeTesterCheapFirst: cascadeTesterCheapFirst, cascadeCheapModelAlias: cascadeCheapModelAlias, cascadeMechanicalReworkCheap: cascadeMechanicalReworkCheap);
        var providerName = variables.GetValueOrDefault("providerName");
        var modelName = variables.GetValueOrDefault("subscriptionModelName");
        var reasoningEffort = variables.GetValueOrDefault("subscriptionReasoningEffort");
        var reasoningEffortReason = variables.GetValueOrDefault("reasoningEffortSelectionReason");
        var complexity = Enum.TryParse<TaskComplexity>(variables.GetValueOrDefault("taskComplexity"), out var parsedComplexity)
            ? parsedComplexity
            : (TaskComplexity?)null;
        if (!Enum.TryParse<PaidRouteClassification>(variables.GetValueOrDefault("paidRoute"), out var paidRoute) ||
            paidRoute == PaidRouteClassification.Unknown)
        {
            throw new InvalidOperationException(
                $"Subscription profile '{profile.Name}' did not resolve an explicit paid-route classification.");
        }
        return new ProfileSubscriptionMetadata(
            variables,
            providerName,
            modelName,
            reasoningEffort,
            reasoningEffortReason,
            complexity,
            paidRoute, variables.GetValueOrDefault("dispatchLane"), variables.GetValueOrDefault("modelSelectionReason"));
    }

    private sealed record ProfileSubscriptionMetadata(
        IReadOnlyDictionary<string, string?> Variables,
        string? ProviderName,
        string? ModelName,
        string? ReasoningEffort,
        string? ReasoningEffortReason,
        TaskComplexity? Complexity,
        PaidRouteClassification PaidRoute, string? DispatchLane, string? ModelSelectionReason);

    public IReadOnlyList<WorkerProfileDispatchResult> SubscriptionDispatchReadyTasks(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        IReadOnlyList<AgentDefinition> agents,
        WorkerProfileCatalog profiles,
        IModelProviderRegistry? providers = null,
        int? reviewAutoRetryStopRound = null,
        WorkerSandboxOptions? sandboxOptions = null,
        int? plannerSampleCount = null,
        ConductorAutonomyPolicy? conductorPolicy = null,
        bool? cascadeTesterCheapFirst = null,
        string? cascadeCheapModelAlias = null, bool? cascadeMechanicalReworkCheap = null,
        WorkerTargetRepositoryFacts? repositoryFacts = null)
    {
        return SubscriptionDispatchReadyBatch(
            kernel,
            workspace,
            goal,
            agents,
            profiles,
            providers,
            reviewAutoRetryStopRound,
            sandboxOptions,
            plannerSampleCount, conductorPolicy, cascadeTesterCheapFirst, cascadeCheapModelAlias, cascadeMechanicalReworkCheap,
            repositoryFacts: repositoryFacts).Dispatches;
    }

    public WorkerProfileReadyBatchResult SubscriptionDispatchReadyBatch(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        IReadOnlyList<AgentDefinition> agents,
        WorkerProfileCatalog profiles,
        IModelProviderRegistry? providers = null,
        int? reviewAutoRetryStopRound = null,
        WorkerSandboxOptions? sandboxOptions = null,
        int? plannerSampleCount = null,
        ConductorAutonomyPolicy? conductorPolicy = null,
        bool? cascadeTesterCheapFirst = null,
        string? cascadeCheapModelAlias = null, bool? cascadeMechanicalReworkCheap = null,
        WorkerTargetRepositoryFacts? repositoryFacts = null)
    {
        ReconcileExitedAssignedProcessRecords(kernel, workspace, goal);
        goal = kernel.GetGoal(goal.Id);
        var intentStore = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var intentAdmissions = goal.Tasks.ToDictionary(task => task.Id,
            task => intentStore.CaptureAdmission(goal.Id.Value, task.Id.Value,
                TaskGraphIdentity.Compute(goal), workspace.SqliteStatePath));
        var held = intentStore.ListHeldTaskIds(goal.Id.Value).Select(id => new TaskId(id)).ToHashSet();
        foreach (var id in held)
            if (intentAdmissions.TryGetValue(id, out var reference))
                intentStore.RecordSuppression(reference, $"selection:{goal.Id.Value}:{id.Value}:{reference.Version}");
        var inventory = InventoryAssignedDispatchAgents.ForBatch(workspace, goal, agents, profiles, held);
        var safeBatch = DispatchReadinessRules.SelectFirstParallelSafeAssignedBatch(goal, agents,
            excludedTaskIds: held.Concat(inventory.Blocked.Keys).ToHashSet());
        EnsureRefinedForSelectedTasks(kernel, workspace, providers, goal, safeBatch.TaskIds);
        goal = kernel.GetGoal(goal.Id);
        EnsureDeveloperTestLaneReadiness(goal, workspace, safeBatch.TaskIds);
        var home = _resolveHome(workspace);
        var batch = WorkerProfileDispatcher.PrepareSubscriptionReadyBatch(
            kernel,
            goal,
            inventory.Agents,
            profiles,
            workspace.PromptDirectory,
            _resolveWorkerDirectory(workspace, goal.Id),
            DateTimeOffset.UtcNow,
            safeBatch.TaskIds,
            reviewAutoRetryStopRound: ResolveReviewAutoRetryStopRound(workspace, reviewAutoRetryStopRound),
            citedPriorEvidenceResolver: CreateCitedPriorEvidenceResolver(workspace),
            sandboxOptions: sandboxOptions,
            plannerSampleCount: ResolvePlannerSampleCount(workspace, plannerSampleCount),
            cascadeTesterCheapFirst: ResolveCascadeTesterCheapFirst(workspace, cascadeTesterCheapFirst, conductorPolicy),
            cascadeCheapModelAlias: ResolveCascadeCheapModelAlias(workspace, cascadeCheapModelAlias, conductorPolicy), cascadeMechanicalReworkCheap: ResolveCascadeMechanicalReworkCheap(workspace, cascadeMechanicalReworkCheap, conductorPolicy),
            orchestratorSkillDirectory: ResolveOrchestratorSkillDirectory(home), integrationBranch: workspace.IntegrationBranch,
            targetHome: WorkerTargetHomeFactory.For(home, workspace),
            deferredEvidenceResolver: CreateDeferredEvidenceResolver(workspace), backlogStorePath: workspace.BacklogStorePath, preparationFindingsResolver: CreateSelectorDiagnosticResolver(kernel, workspace), workerTools: CreateWorkerToolsInstaller(home),
            reducedDeveloperPackage: ResolveReducedDeveloperPackage(workspace, conductorPolicy),
            repositoryFacts: repositoryFacts);
        foreach (var prepared in batch.Dispatches)
            intentStore.BindPreparedAdmission(intentAdmissions[prepared.Task.Id], prepared.Task.LastDispatch!.DispatchedAt);
        return batch with { Blocked = [.. batch.Blocked.Where(item => !inventory.Blocked.ContainsKey(new TaskId(item.TaskId))), .. inventory.Blocked.Values] };
    }

    public WorkerProfileDispatchResult SubscriptionDispatchTask(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal goal,
        TaskSpec task,
        IReadOnlyList<AgentDefinition> agents,
        WorkerProfileCatalog profiles,
        DispatchModelOverride? modelOverride = null,
        bool allowGitReference = false,
        IModelProviderRegistry? providers = null,
        int? reviewAutoRetryStopRound = null,
        int? plannerSampleCount = null,
        ConductorAutonomyPolicy? conductorPolicy = null,
        bool? cascadeTesterCheapFirst = null,
        string? cascadeCheapModelAlias = null, bool? cascadeMechanicalReworkCheap = null,
        ProviderAvailabilityResolver? providerAvailability = null,
        WorkerTargetRepositoryFacts? repositoryFacts = null)
    {
        if (InventoryAssignedDispatchAgents.Resolve(workspace, task, profiles) is { } inventoryAgent)
        {
            agents = [inventoryAgent];
            modelOverride = null;
        }

        var intentStore = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var intentAdmission = intentStore.CaptureAdmission(goal.Id.Value, task.Id.Value,
            TaskGraphIdentity.Compute(goal), workspace.SqliteStatePath);
        EnsureRefinedForTask(kernel, workspace, providers, goal, task);
        goal = kernel.GetGoal(goal.Id);
        EnsureDeveloperTestLaneReadiness(goal, workspace, [task.Id]);
        var home = _resolveHome(workspace);
        var workingDirectory = GoalWorkerDirectory.Resolve(workspace, goal.Id);
        var cheapFirst = ResolveCascadeTesterCheapFirst(workspace, cascadeTesterCheapFirst, conductorPolicy);
        var cheapModel = ResolveCascadeCheapModelAlias(workspace, cascadeCheapModelAlias, conductorPolicy);
        var mechanicalReworkCheap = ResolveCascadeMechanicalReworkCheap(workspace, cascadeMechanicalReworkCheap, conductorPolicy);
        var skillDirectory = ResolveOrchestratorSkillDirectory(home);
        var targetHome = WorkerTargetHomeFactory.For(home, workspace);
        string ResolveProfile(AgentDefinition agent) => modelOverride?.ProfileName is { Length: > 0 } explicitProfile
            ? explicitProfile
            : WorkerProfileDispatcher.ResolveSubscriptionProfileName(agent, goal, task, profiles,
                cascadeTesterCheapFirst: cheapFirst, cascadeCheapModelAlias: cheapModel,
                cascadeMechanicalReworkCheap: mechanicalReworkCheap, modelOverride: modelOverride);
        var checkAvailability = providerAvailability is not null && DispatchReadinessRules.IsSubscriptionStartCandidate(task) &&
            task.LastVerification?.Succeeded is not true;
        ProviderUnavailableHold? omittedHold = null;
        if (checkAvailability &&
            AssignedAgentResolver.ResolveOmittedDefaultSeat(goal, task, agents, providerAvailability, out omittedHold) is { } omittedSeat)
            agents = [.. agents, omittedSeat];

        if (providerAvailability is not null && checkAvailability &&
            agents.FirstOrDefault(agent => agent.Id == task.AssignedAgentId) is { } assigned &&
            ((modelOverride?.ProfileName is { Length: > 0 } ? null : omittedHold) ??
                providerAvailability.GetUnavailableForProfile(ResolveProfile(assigned))) is { } unavailable)
        {
            // Explicit profiles and models pin the binding. Reasoning effort can follow the replacement.
            if (modelOverride is null or { ProfileName: null or "", ModelName: null or "" })
            {
                var substitution = new ProviderHoldAgentSubstitution(kernel, agents, (viewGoal, viewTask, holdScope) =>
                    WorkerProfileDispatcher.PreflightSubscriptionTask(viewGoal, viewTask, agents, profiles, workingDirectory,
                        DateTimeOffset.UtcNow, modelOverride, allowGitReference: allowGitReference, providerHoldScope: holdScope,
                        cascadeTesterCheapFirst: cheapFirst, cascadeCheapModelAlias: cheapModel,
                        cascadeMechanicalReworkCheap: mechanicalReworkCheap, orchestratorSkillDirectory: skillDirectory,
                        integrationBranch: workspace.IntegrationBranch, targetHome: targetHome), availability: providerAvailability);
                substitution.ApplyPreparedUnavailable(goal, task.Id, unavailable);
                goal = kernel.GetGoal(goal.Id);
                task = kernel.GetTask(goal.Id, task.Id);
            }

            if (task.AssignedAgentId == assigned.Id)
                throw new ProviderUnavailableDispatchException(RecordProviderUnavailableBlock(kernel, goal, task, unavailable));

            var replacement = AssignedAgentResolver.Resolve(task, agents);
            if (providerAvailability.GetUnavailableForProfile(ResolveProfile(replacement)) is { } replacementUnavailable)
                throw new ProviderUnavailableDispatchException(RecordProviderUnavailableBlock(kernel, goal, task, replacementUnavailable));
        }

        WorkerProfileDispatchResult prepared;
        try
        {
            prepared = WorkerProfileDispatcher.PrepareSubscriptionTask(
                kernel,
                goal,
                task,
                agents,
                profiles,
                workspace.PromptDirectory,
                workingDirectory,
                DateTimeOffset.UtcNow,
                modelOverride,
                allowGitReference,
                reviewAutoRetryStopRound: ResolveReviewAutoRetryStopRound(workspace, reviewAutoRetryStopRound, conductorPolicy),
                citedPriorEvidenceResolver: CreateCitedPriorEvidenceResolver(workspace),
                plannerSampleCount: ResolvePlannerSampleCount(workspace, plannerSampleCount, conductorPolicy),
                cascadeTesterCheapFirst: cheapFirst,
                cascadeCheapModelAlias: cheapModel, cascadeMechanicalReworkCheap: mechanicalReworkCheap,
                orchestratorSkillDirectory: skillDirectory, integrationBranch: workspace.IntegrationBranch,
                targetHome: targetHome,
                deferredEvidenceResolver: CreateDeferredEvidenceResolver(workspace), backlogStorePath: workspace.BacklogStorePath, preparationFindingsResolver: CreateSelectorDiagnosticResolver(kernel, workspace), workerTools: CreateWorkerToolsInstaller(home),
                reducedDeveloperPackage: ResolveReducedDeveloperPackage(workspace, conductorPolicy),
                repositoryFacts: repositoryFacts);
        }
        catch (KeyNotFoundException ex) when (task.AssignedAgentId is not null &&
            !agents.Any(agent => agent.Id == task.AssignedAgentId))
        {
            throw AssignmentHold(DispatchAssignmentHoldCode.AgentNotFound, task, ex.Message, task.AssignedAgentId.Value);
        }
        intentStore.BindPreparedAdmission(intentAdmission, prepared.Task.LastDispatch!.DispatchedAt);
        return prepared;
    }

    private static CitedPriorEvidenceResolver CreateCitedPriorEvidenceResolver(OrchestratorWorkspace workspace) =>
        CitedPriorEvidenceResolver.ForWorkspace(workspace.SqliteStatePath, workspace.OrchestratorDirectory);

    private static Func<Goal, string?, DeferredNoChangeEvidenceContext> CreateDeferredEvidenceResolver(OrchestratorWorkspace workspace)
    {
        var reader = OwnedChildAttemptCoordinatorFactory.CreateFocusedEvidence(workspace, DotnetBuildStorageLayout.CaptureStorageRoot());
        return reader.CaptureDeferredEvidenceContext;
    }

    private static Func<Goal, string?, IReadOnlyList<string>> CreateSelectorDiagnosticResolver(
        AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace) => (goal, candidate) =>
        GateTestSelectorDiagnosticPreparation.Build(goal, candidate, workspace.ResolveExecutionDirectory(goal.Id),
            workspace.OrchestratorDirectory, kernel.HumanInputRequests, workspace.ProjectHomeDirectoryOrNull);

    private static string ResolveOrchestratorSkillDirectory(OrchestratorHome home) =>
        Path.Combine(home.InstallRootDirectory, ".agents", "skills");

    private static int ResolveReviewAutoRetryStopRound(
        OrchestratorWorkspace workspace,
        int? reviewAutoRetryStopRound,
        ConductorAutonomyPolicy? conductorPolicy = null) =>
        reviewAutoRetryStopRound ??
        conductorPolicy?.ReviewAutoRetryStopRound ??
        ConductorAutonomyPolicy.LoadFromOrchestratorDirectory(
            new DirectoryInfo(workspace.OrchestratorDirectory)).ReviewAutoRetryStopRound;

    private static int ResolvePlannerSampleCount(
        OrchestratorWorkspace workspace,
        int? plannerSampleCount,
        ConductorAutonomyPolicy? conductorPolicy = null) =>
        plannerSampleCount ??
        conductorPolicy?.PlannerSampleCount ??
        ConductorAutonomyPolicy.LoadFromOrchestratorDirectory(
            new DirectoryInfo(workspace.OrchestratorDirectory)).PlannerSampleCount;

    private static bool ResolveCascadeTesterCheapFirst(OrchestratorWorkspace workspace, bool? explicitValue,
        ConductorAutonomyPolicy? policy = null) => explicitValue ?? policy?.CascadeTesterCheapFirst ??
        ConductorAutonomyPolicy.LoadFromOrchestratorDirectory(new DirectoryInfo(workspace.OrchestratorDirectory)).CascadeTesterCheapFirst;

    private static bool ResolveCascadeMechanicalReworkCheap(OrchestratorWorkspace workspace, bool? explicitValue,
        ConductorAutonomyPolicy? policy = null) => explicitValue ?? policy?.CascadeMechanicalReworkCheap ??
        ConductorAutonomyPolicy.LoadFromOrchestratorDirectory(new DirectoryInfo(workspace.OrchestratorDirectory)).CascadeMechanicalReworkCheap;

    private static bool ResolveReducedDeveloperPackage(OrchestratorWorkspace workspace, ConductorAutonomyPolicy? policy) =>
        policy?.Features.ReducedDeveloperPackage ??
        ConductorAutonomyPolicy.LoadFromOrchestratorDirectory(new DirectoryInfo(workspace.OrchestratorDirectory)).Features.ReducedDeveloperPackage;

    private static string ResolveCascadeCheapModelAlias(OrchestratorWorkspace workspace, string? explicitValue,
        ConductorAutonomyPolicy? policy = null)
    {
        var alias = explicitValue ?? policy?.CascadeCheapModelAlias ??
            ConductorAutonomyPolicy.LoadFromOrchestratorDirectory(new DirectoryInfo(workspace.OrchestratorDirectory)).CascadeCheapModelAlias;
        return !string.IsNullOrWhiteSpace(alias) ? alias : throw new ArgumentException("cascadeCheapModelAlias must not be empty.");
    }

    private static void EnsureDeveloperTestLaneReadiness(
        Goal goal, OrchestratorWorkspace workspace, IReadOnlyCollection<TaskId> taskIds)
    {
        var blocker = DeveloperTestLaneBlocker(goal, workspace, taskIds);
        if (blocker is not null) throw new InvalidOperationException(blocker);
    }

    private static string? DeveloperTestLaneBlocker(
        Goal goal, OrchestratorWorkspace workspace, IReadOnlyCollection<TaskId> taskIds)
    {
        if (!goal.Tasks.Any(task => taskIds.Contains(task.Id) && task.RequiredRole == AgentRole.Developer)) return null;
        var blockers = GoalReadinessPreflight.PlannedTestLaneFindings(goal,
            workspace.ResolveExecutionDirectory(goal.Id), workspace.ProjectHomeDirectoryOrNull)
            .Where(finding => finding.Severity == GoalReadinessSeverity.Blocker).ToArray();
        return blockers.Length == 0 ? null : "Goal readiness preflight blocked Developer dispatch. " +
            string.Join("; ", blockers.Select(finding => $"{finding.Kind}: {finding.Message}"));
    }

    private static void EnsureRefinedForSelectedTasks(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        IModelProviderRegistry? providers,
        Goal goal,
        IReadOnlySet<TaskId> taskIds)
    {
        var selected = goal.Tasks.Where(task => taskIds.Contains(task.Id)).ToArray();
        if (selected.Length == 0)
        {
            var assignedCandidates = goal.Tasks.Where(DispatchReadinessRules.IsSubscriptionStartCandidate).ToArray();
            if (GoalRefinementWorkCoordinator.HasPendingWork(goal) &&
                assignedCandidates.Length > 0 &&
                assignedCandidates.All(task => task.RequiredRole != AgentRole.Researcher))
            {
                EnsureRefinedForSpecConsumer(kernel, workspace, providers, goal);
            }

            return;
        }

        if (goal.RefinedSpec is null && selected.All(task => task.RequiredRole == AgentRole.Researcher))
            return;

        EnsureRefinedForSpecConsumer(kernel, workspace, providers, goal);
    }

    private static void EnsureRefinedForTask(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        IModelProviderRegistry? providers,
        Goal goal,
        TaskSpec task)
    {
        if (goal.RefinedSpec is null && task.RequiredRole == AgentRole.Researcher)
            return;

        EnsureRefinedForSpecConsumer(kernel, workspace, providers, goal);
    }

    internal static void EnsureRefinedForSpecConsumer(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        IModelProviderRegistry? providers,
        Goal goal)
    {
        var current = kernel.GetGoal(goal.Id);
        if ((GoalRefinementWorkCoordinator.HasPendingWork(current) || current.RefinedSpec is not null) &&
            TryHydrateStoreRefinedSpec(kernel, workspace, current))
        {
            current = kernel.GetGoal(goal.Id);
        }

        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var outboxState = repository
            .GetOutboxStateAsync(GoalRefinementWorkCoordinator.MessageId(goal.Id))
            .GetAwaiter()
            .GetResult();
        var clarificationFacts = new GoalRefinementClarificationFacts(
            CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory)
                .ListAsync(goal.Id.Value)
                .GetAwaiter()
                .GetResult());
        var readiness = GoalRefinementGate.Evaluate(current, outboxState, clarificationFacts);

        switch (readiness.Readiness)
        {
            case GoalRefinementReadiness.Ready:
                return;

            case GoalRefinementReadiness.AwaitingClarification:
                throw new InvalidOperationException(readiness.Detail);

            case GoalRefinementReadiness.Pending:
                ThrowPending(
                    workspace,
                    goal.Id,
                    readiness.Detail,
                    outboxState.Status,
                    outboxState.ProcessingStartedAt,
                    outboxState.Message.CreatedAt,
                    repaired: false);
                return;

            case GoalRefinementReadiness.RepairRequired:
                var ensured = repository
                    .EnsureOutboxMessageAsync(GoalRefinementWorkCoordinator.CreateMessage(goal.Id))
                    .GetAwaiter()
                    .GetResult();
                if (ensured.Disposition == OrchestratorStateOutboxEnsureDisposition.Failed)
                    ThrowFailed(goal.Id, ensured.State.Detail);
                if (ensured.Disposition == OrchestratorStateOutboxEnsureDisposition.Quarantined)
                    ThrowQuarantined(goal.Id, ensured.State.Detail);
                if (string.Equals(readiness.Detail, "resolved-answers-pending-sync", StringComparison.Ordinal) &&
                    ensured.Disposition == OrchestratorStateOutboxEnsureDisposition.Acquired)
                    GoalRefinementWorkCoordinator.ResetFailedClaimEscalation(workspace, goal.Id);
                GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
                ThrowPending(
                    workspace,
                    goal.Id,
                    $"repair={ensured.Disposition.ToString().ToLowerInvariant()}",
                    ensured.State.Status,
                    ensured.State.ProcessingStartedAt,
                    ensured.State.Message.CreatedAt,
                    repaired: true);
                return;

            case GoalRefinementReadiness.Failed:
                if (SpecRefinementTransientFailureClassifier.IsTransient(readiness.Detail))
                {
                    if (StateDbWriteSession.IsActiveFor(workspace.SqliteStatePath))
                        throw new StateDbCommitBeforeRethrowException(
                            () => BuildTransientRetryException(workspace, goal.Id, outboxState!));
                    throw BuildTransientRetryException(workspace, goal.Id, outboxState!);
                }
                SpecRefinementTransientRetryStore.ForWorkspace(workspace).Reset(goal.Id);
                ThrowFailed(goal.Id, readiness.Detail);
                return;

            case GoalRefinementReadiness.Quarantined:
                ThrowQuarantined(goal.Id, readiness.Detail);
                return;

            default:
                throw new InvalidOperationException(
                    $"Unknown goal-refinement readiness '{readiness.Readiness}'.");
        }

        static void ThrowPending(
            OrchestratorWorkspace workspace,
            GoalId goalId,
            string stateDetail,
            OrchestratorStateOutboxStatus outboxStatus,
            DateTimeOffset? processingStartedAt,
            DateTimeOffset createdAt,
            bool repaired)
        {
            if (StateDbWriteSession.IsActiveFor(workspace.SqliteStatePath))
            {
                throw new StateDbCommitBeforeRethrowException(
                    () => BuildPendingException(
                        workspace,
                        goalId,
                        stateDetail,
                        outboxStatus,
                        processingStartedAt,
                        createdAt,
                        repaired));
            }

            throw BuildPendingException(
                workspace,
                goalId,
                stateDetail,
                outboxStatus,
                processingStartedAt,
                createdAt,
                repaired);
        }

        static InvalidOperationException BuildPendingException(
            OrchestratorWorkspace workspace,
            GoalId goalId,
            string stateDetail,
            OrchestratorStateOutboxStatus outboxStatus,
            DateTimeOffset? processingStartedAt,
            DateTimeOffset createdAt,
            bool repaired)
        {
            var launch = GoalRefinementWorkCoordinator.TryLaunchIfDue(
                workspace,
                goalId,
                outboxStatus,
                processingStartedAt);
            var failedClaims = GoalRefinementWorkCoordinator.GetConsecutiveFailedClaims(workspace, goalId);
            var failedClaimsDetail = failedClaims > 0
                ? $" consecutive_failed_claims={failedClaims}"
                : string.Empty;
            return SpecRefinementPendingException(
                $"SPEC_REFINEMENT_PENDING goal={goalId.Value} owner=durable-outbox " +
                $"executor_started={launch.Started.ToString().ToLowerInvariant()} " +
                $"state={stateDetail} repaired={repaired.ToString().ToLowerInvariant()} " +
                $"pending_age={GoalRefinementWorkCoordinator.FormatPendingAge(createdAt)}" +
                $"{failedClaimsDetail} detail={launch.Detail}", outboxStatus);
        }

        static InvalidOperationException BuildTransientRetryException(
            OrchestratorWorkspace workspace, GoalId goalId, OrchestratorStateOutboxState failedState)
        {
            var retry = GoalRefinementWorkCoordinator.AdvanceTransientRetry(workspace, goalId, failedState);
            if (retry.ExhaustionDetail is { } exhaustion)
                return new InvalidOperationException(exhaustion);
            return SpecRefinementPendingException(
                $"SPEC_REFINEMENT_PENDING goal={goalId.Value} owner=durable-outbox state=transient-retry " +
                $"reason=retrying-after-transient-lock transient_retry_attempt={retry.Attempts} " +
                $"transient_retry_limit={GoalRefinementWorkCoordinator.ConsecutiveTransientRetryLimit} " +
                $"executor_started={retry.Launch.Started.ToString().ToLowerInvariant()} " +
                $"launch_detail={retry.Launch.Detail} last_failure={failedState.Detail}",
                OrchestratorStateOutboxStatus.Pending);
        }

        static void ThrowFailed(GoalId goalId, string? detail)
        {
            var failure = string.IsNullOrWhiteSpace(detail) ? "last-executor-failed" : detail;
            var diagnostic = failure.StartsWith("SPEC_REFINEMENT_FAILED", StringComparison.Ordinal)
                ? $"SPEC_REFINEMENT_FAILED goal={goalId.Value} {failure["SPEC_REFINEMENT_FAILED".Length..].TrimStart()}"
                : $"SPEC_REFINEMENT_FAILED goal={goalId.Value} owner=durable-outbox phase=executor detail={failure}";
            throw new InvalidOperationException(GoalRefinementWorkCoordinator.WithRecoveryNextStep(diagnostic));
        }

        static void ThrowQuarantined(GoalId goalId, string? detail) =>
            throw new InvalidOperationException(
                $"SPEC_REFINEMENT_OPERATOR_RECOVERY goal={goalId.Value} owner=durable-outbox " +
                $"state=quarantined detail={detail ?? "operator-recovery-required"}");
    }

    private static bool TryHydrateStoreRefinedSpec(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        Goal current)
    {
        GoalSnapshot? stored;
        try
        {
            stored = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath)
                .LoadGoalAsync(current.Id)
                .GetAwaiter()
                .GetResult();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 &&
            string.Equals(ex.Message, "SQLite Error 1: 'no such table: goals'.", StringComparison.Ordinal))
        {
            // In-memory dispatch can precede state-store initialization.
            return false;
        }
        if (stored is null)
            return false;
        var storedSpec = RefinedSpecSnapshotAccess.GetCurrent(stored);
        if (storedSpec is null && RefinedSpecSnapshotAccess.UsesLegacyTopLevel(stored.RefinedSpecVersions?.Count ?? 0))
            return false;

        if (current.RefinedSpec is { } currentSpec)
        {
            if (stored.IsMetadataOnly || storedSpec is null)
                return false;
            var storedVersion = stored.RefinedSpecVersions?.LastOrDefault(version => version.SupersededByVersion is null);

            // Compare the current versions, not historical entries or unrelated snapshot metadata.
            var hasHigherVersion = (storedVersion?.Version ?? 1) > current.AuthoritativeRefinedSpecVersion!.Version;
            var hasSynchronizedAnswer = currentSpec.OpenQuestions.Any(question =>
                string.Equals(question.Status, "Open", StringComparison.OrdinalIgnoreCase) &&
                storedSpec.OpenQuestions.Any(storedQuestion =>
                    string.Equals(storedQuestion.Id, question.Id, StringComparison.Ordinal) &&
                    !string.Equals(storedQuestion.Status, "Open", StringComparison.OrdinalIgnoreCase) &&
                    storedQuestion.Answer is not null));
            if (!hasHigherVersion && !hasSynchronizedAnswer)
                return false;
        }

        kernel.ReplaceGoalWithSnapshot(stored);
        return true;
    }

    private void ReconcileExitedAssignedProcessRecords(
        AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace, Goal goal)
    {
        var runner = new BackgroundDispatchRunner(
            isStillRunning: _isProcessRunning,
            readProcessIdentity: processId => _readProcessIdentity(processId) is { } identity
                ? (identity.StartedAt, identity.ImagePath)
                : null,
            completionBuildEvidence: new CompletionBuildEvidenceCoordinator(workspace.SqliteStatePath, workspace.ExecutionDirectory))
        {
            RetryCorrectionConditionOracle = SourceSizeRatchetObligationOracle.Evaluate,
            WorkerBuildInvocations = WorkerBuildInvocationOperations.ForWorkspace(workspace, () => _resolveHome(workspace)),
            NodeDependencyInstall = WorkerNodeDependencyInstallSource.For(workspace.ProjectHomeDirectoryOrNull),
            DeclaredToolHomes = () => AcceptanceGateEngineSettings.Load(
                workspace.RootDirectory, workspace.ProjectHomeDirectoryOrNull).DeclaredToolHomes,
            OperatorIntents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory)
        };
        StaleDispatchProcessReconciler.Reconcile(
            kernel,
            runner,
            goal,
            StaleDispatchProcessReconciler.AssignedOnly,
            _isProcessRunning,
            _readProcessIdentity);
    }

    private bool HasLiveTrackedProcess(TaskProcessRecord process)
        => StaleDispatchProcessReconciler.HasLiveOrUnknownTrackedProcess(
            process,
            _isProcessRunning,
            _readProcessIdentity);

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return true;
        }
    }

    public ProcessBatchExecutionResult RefreshDispatches(
        AgentOrchestratorKernel kernel,
        Goal goal,
        BackgroundDispatchRunner? runner = null)
    {
        runner ??= new BackgroundDispatchRunner { RetryCorrectionConditionOracle = SourceSizeRatchetObligationOracle.Evaluate };
        var plan = kernel.BuildProcessBatchPlan(goal.Id, ProcessBatchActionKind.RefreshDispatches);
        var refreshed = new List<TaskSpec>();
        var outcomes = new List<DispatchRefreshOutcome>();

        foreach (var item in plan.Items.Where(item => item.Status == ProcessBatchItemStatus.Ready))
        {
            var task = goal.Tasks.Single(task => task.Id == item.TaskId);
            outcomes.Add(runner.RefreshLatestProcessWithOutcome(kernel, goal.Id, task.Id));
            refreshed.Add(task);
        }

        return new ProcessBatchExecutionResult(plan, refreshed, RefreshOutcomes: outcomes);
    }
}
