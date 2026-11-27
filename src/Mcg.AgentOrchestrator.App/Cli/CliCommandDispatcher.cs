using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliCommandDispatcher
{
public static bool ExecuteCommand(
    IReadOnlyList<string> parts,
    AgentOrchestratorKernel kernel,
    OrchestratorWorkspace workspace,
    ref IReadOnlyList<AgentDefinition> agents,
    IModelProviderRegistry providers,
    ref WorkerProfileCatalog workerProfiles,
    ref Goal? currentGoal,
    Func<AgentOrchestratorKernel>? reloadKernel = null,
    Action<AgentOrchestratorKernel>? persistKernel = null,
    Func<AcceptanceMergeCommitRequest, AcceptanceMergeCommitResult>? finalizeAcceptanceMerge = null,
    Action<AgentOrchestratorKernel, IReadOnlyCollection<GoalId>>? persistGoalKernel = null,
    IGoalAcceptanceVerifier? acceptanceVerifier = null,
    Func<long>? goalMarkLandedElapsedMilliseconds = null,
    CliPhaseTimingRecorder? phaseTimings = null,
    TimeSpan? stableSlotAcquisitionTimeout = null,
    Func<TimeSpan?, Action<DotnetBuildStableSlotWait>?, DotnetBuildEnvironmentLease>? stableSlotSelector = null,
    Action? releaseConductLoopLease = null,
    Action? reacquireConductLoopLease = null,
    Func<AgentOrchestratorKernel>? reloadResolvedParkedHumanWaitKernel = null,
    Func<AgentOrchestratorKernel>? reloadParkedGoalSafetyNetKernel = null,
    Action<OrchestratorStateOutboxMessage>? registerStateOutboxMessage = null,
    Func<IReadOnlyCollection<string>, AgentOrchestratorKernel>? reloadKernelForGoals = null,
    Action<string>? registerPostCommitFailure = null,
    TextReader? standardInput = null,
    bool? isStandardInputRedirected = null,
    Action? registerAcceptanceGuardAbort = null,
    Func<AcceptanceMergeGuardPreflightRequest, AcceptanceMergeGuardPreflightResult>? prepareAcceptanceMergeGuard = null,
    Action<Goal, string, IReadOnlyCollection<string>?>? finalizeGoalCreation = null,
    IGoalLifecycleEventWriter? eventWriter = null,
    CollaborationItemRaise? refinementCollaborationItemRaise = null,
    Func<AgentOrchestratorKernel, IReadOnlyCollection<GoalId>, IReadOnlyList<GoalSnapshotCheckpointResult>>? checkpointGoalKernel = null,
    TransientSqliteLoadHold? initialConductLoopLoadHold = null,
    Action<Goal, GoalReplacementCommand, string>? finalizeGoalReplacement = null,
    Action? reportGoalCreationProgress = null,
    Action<AgentOrchestratorKernel, IReadOnlyCollection<GoalId>>? persistCriticalGoalKernel = null,
    Action<GoalSnapshot>? recordDurableGoalBaseline = null,
    WorktreeCleanupContext? cleanupContext = null,
    IClock? diagnosticsClock = null,
    Action<Action>? registerPostCommitAction = null,
    Func<IReadOnlyCollection<GoalId>, AgentOrchestratorKernel>? loadOperatorIntentTargets = null,
    BacklogIntakeContinuationHost? backlogContinuation = null,
    Action<Goal, string>? commitBacklogIntakeGoal = null)
{
    CliCommandHelp.ValidateGoalCreationOptions(parts);
    if (RecordControlReceiptCommand.IsCommand(parts))
    {
        if (!CliCommandHelp.TryPrintStartupHelp(parts))
            RecordControlReceiptCommand.Execute(parts, kernel, workspace);
        return false;
    }
    if (CliArgumentParser.IsAskGoal(parts))
    {
        if (CliCommandHelp.TryPrintStartupHelp(parts)) return false;
        var askGoalArgs = CliArgumentParser.ParseAskGoalArgs(parts);
        _ = CliArgumentParser.ResolveAskGoalTarget(askGoalArgs, kernel, currentGoal);
    }
    eventWriter ??= new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory, kernel: kernel, integrationBranch: workspace.IntegrationBranch);
    kernel.SetEventWriter(eventWriter);
    kernel.SetCandidatePatchEquivalence(new GoalWorktreeCandidatePatchEquivalence(
        workspace.ExecutionDirectory, workspace.IntegrationBranch));
    var operationCleanupContext = cleanupContext ?? WorktreeCleanupContext.Load(
        attentionStoreDirectory: workspace.OrchestratorDirectory);
    var context = new CliExecutionContext(
        kernel,
        workspace,
        providers,
        agents,
        workerProfiles,
        currentGoal,
        reloadKernel,
        persistKernel,
        finalizeAcceptanceMerge,
        persistGoalKernel,
        phaseTimings: phaseTimings,
        releaseConductLoopLease: releaseConductLoopLease,
        reacquireConductLoopLease: reacquireConductLoopLease,
        reloadResolvedParkedHumanWaitKernel: reloadResolvedParkedHumanWaitKernel,
        reloadParkedGoalSafetyNetKernel: reloadParkedGoalSafetyNetKernel,
        registerStateOutboxMessage: registerStateOutboxMessage,
        reloadKernelForGoals: reloadKernelForGoals,
        registerPostCommitFailure: registerPostCommitFailure,
        standardInput: standardInput,
        isStandardInputRedirected: isStandardInputRedirected,
        registerAcceptanceGuardAbort: registerAcceptanceGuardAbort,
        prepareAcceptanceMergeGuard: prepareAcceptanceMergeGuard,
        finalizeGoalCreation: finalizeGoalCreation,
        refinementCollaborationItemRaise: refinementCollaborationItemRaise,
        checkpointGoalKernel: checkpointGoalKernel,
        initialConductLoopLoadHold: initialConductLoopLoadHold,
        finalizeGoalReplacement: finalizeGoalReplacement,
        reportGoalCreationProgress: reportGoalCreationProgress,
        persistCriticalGoalKernel: persistCriticalGoalKernel,
        recordDurableGoalBaseline: recordDurableGoalBaseline,
        registerPostCommitAction: registerPostCommitAction,
        loadOperatorIntentTargets: loadOperatorIntentTargets)
    {
        EventWriter = eventWriter,
        BacklogContinuation = backlogContinuation,
        CommitBacklogIntakeGoal = commitBacklogIntakeGoal,
        AcceptanceVerifier = acceptanceVerifier ?? new GoalAcceptanceVerifier(
            CrosswalkExecutableComposition.ForProcess,
            operationCleanupContext.Hooks.BuildStorageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot(),
            workspace.OrchestratorDirectory),
        RunInjectedAcceptanceVerifierInCurrentProcess = acceptanceVerifier is not null,
        GoalMarkLandedElapsedMilliseconds = goalMarkLandedElapsedMilliseconds,
        StableSlotAcquisitionTimeout = stableSlotAcquisitionTimeout,
        StableSlotSelector = stableSlotSelector,
        CleanupContext = operationCleanupContext,
        DiagnosticsClock = diagnosticsClock
    };
    bool changed;
    try
    {
        changed = CliCommandHandlers.Execute(parts, context);
    }
    finally
    {
        // Assign even when Execute throws: goal-create can hold later on SPEC_REFINEMENT_PENDING.
        agents = context.Agents;
        workerProfiles = context.WorkerProfiles;
        currentGoal = context.CurrentGoal;
    }

    return changed;
}
}
