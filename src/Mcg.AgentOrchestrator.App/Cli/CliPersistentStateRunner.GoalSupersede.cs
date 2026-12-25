using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static partial class CliPersistentStateRunner
{
    private static bool ExecuteGoalSupersedeTransition(
        IReadOnlyList<string> args,
        ITransactionalOrchestratorStateRepository stateRepository,
        OrchestratorWorkspace workspace,
        ref Goal? currentGoal)
    {
        var command = CliCommandHandlers.IsStopSupersedeAlias(args)
            ? CliCommandHandlers.PrepareGoalSupersedeCommandFromStopAlias(args)
            : CliCommandHandlers.PrepareGoalSupersedeCommand(args);
        var currentGoalId = currentGoal?.Id;
        var goalId = ResolveSingleGoalCommandGoalId(stateRepository, currentGoalId?.Value, command.GoalSelector);
        var outcome = ExecuteGoalSupersedeApplication(command, goalId, currentGoalId, stateRepository, out var pendingMessageIds);
        if (outcome.Goal is not null)
        {
            currentGoal = outcome.Goal;
        }

        CliCommandHandlers.RenderGoalSupersedeOutcome(outcome, workspace,
            pendingMessageIds is null ? null : () => DeliverCommittedGoalLifecycleEvents(
                (IOrchestratorStateOutboxRepository)stateRepository, workspace, goalId, GoalStatus.Superseded, pendingMessageIds));
        return outcome.ShouldSave;
    }

    internal static CliCommandHandlers.GoalLifecycleTransitionOutcome ExecuteGoalSupersedeApplication(
        CliCommandHandlers.GoalSupersedeCommand command,
        GoalId goalId,
        GoalId? currentGoalId,
        ITransactionalOrchestratorStateRepository stateRepository) =>
        ExecuteGoalSupersedeApplication(command, goalId, currentGoalId, stateRepository, out _);

    private static CliCommandHandlers.GoalLifecycleTransitionOutcome ExecuteGoalSupersedeApplication(
        CliCommandHandlers.GoalSupersedeCommand command,
        GoalId goalId,
        GoalId? currentGoalId,
        ITransactionalOrchestratorStateRepository stateRepository,
        out IReadOnlyList<string>? pendingMessageIds) =>
        TransactLifecycleBatch(stateRepository, "cli:supersede-goal", goalId,
            kernel => CliCommandHandlers.ApplyGoalSupersedeWithoutRendering(command, kernel, goalId, currentGoalId),
            out _, out pendingMessageIds);

    private static CliCommandHandlers.GoalLifecycleTransitionOutcome TransactGoalLifecycleTransitionWithOutbox(
        ITransactionalOrchestratorStateRepository stateRepository,
        string operationName,
        GoalId goalId,
        Func<AgentOrchestratorKernel, CliCommandHandlers.GoalLifecycleTransitionOutcome> apply,
        out AgentOrchestratorKernel? committedKernel,
        out string? pendingMessageId)
    {
        var outcome = TransactLifecycleBatch(stateRepository, operationName, goalId,
            apply, out committedKernel, out var ids);
        pendingMessageId = ids?.SingleOrDefault();
        return outcome;
    }

    private static CliCommandHandlers.GoalLifecycleTransitionOutcome TransactLifecycleBatch(
        ITransactionalOrchestratorStateRepository stateRepository,
        string operationName,
        GoalId goalId,
        Func<AgentOrchestratorKernel, CliCommandHandlers.GoalLifecycleTransitionOutcome> apply,
        out AgentOrchestratorKernel? committedKernel,
        out IReadOnlyList<string>? pendingMessageIds)
    {
        pendingMessageIds = null;
        if (stateRepository is not IOrchestratorStateOutboxRepository)
            return TransactGoalSnapshotTransition(stateRepository, operationName, goalId, apply, out committedKernel);

        try
        {
            var committed = stateRepository.TransactGoalStateWithOutboxAsync(
                operationName, goalId, (state, _) =>
                {
                    if (state is null)
                        throw new KeyNotFoundException($"Goal '{goalId.Value}' was not found.");
                    var kernel = RestoreGoalExactly(state.Goal);
                    var result = apply(kernel);
                    var updated = GoalLifecycleBatch.Export(kernel, state, ref result);
                    var messages = GoalLifecycleBatch.Messages(result);
                    return Task.FromResult((result.ShouldSave, (GoalStateSnapshot?)updated,
                        (Outcome: result, Kernel: kernel, MessageIds: messages.Select(message => message.Id).ToArray()), messages));
                }).GetAwaiter().GetResult();
            committedKernel = committed.Kernel;
            pendingMessageIds = committed.MessageIds;
            return committed.Outcome;
        }
        catch (GoalTransactionConflictException)
        {
            committedKernel = null;
            return new CliCommandHandlers.GoalLifecycleTransitionOutcome(
                CliCommandHandlers.GoalLifecycleTransitionDisposition.ConflictExhausted, goalId, ObservedStatus: null);
        }
    }

    private static void DeliverCommittedGoalLifecycleEvents(IOrchestratorStateOutboxRepository repository,
        OrchestratorWorkspace workspace, GoalId goalId, GoalStatus status, IReadOnlyList<string> ids)
    {
        foreach (var id in ids)
            DeliverCommittedGoalLifecycleEvent(repository, workspace, goalId, status, id);
    }
}
