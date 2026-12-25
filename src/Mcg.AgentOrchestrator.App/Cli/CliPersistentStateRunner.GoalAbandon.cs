using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static partial class CliPersistentStateRunner
{
    private static bool ExecuteGoalAbandonTransition(
        IReadOnlyList<string> args,
        ITransactionalOrchestratorStateRepository stateRepository,
        OrchestratorWorkspace workspace,
        ref Goal? currentGoal)
    {
        var command = CliCommandHandlers.PrepareGoalAbandonCommand(args);
        var goalId = ResolveSingleGoalCommandGoalId(stateRepository, currentGoal?.Id.Value, command.GoalSelector);
        var hooks = WorktreeCleanupContext.Load(attentionStoreDirectory: workspace.OrchestratorDirectory).Hooks;
        var outcome = ExecuteGoalAbandonApplication(command, goalId, stateRepository, workspace, hooks,
            out var committedKernel, out var pendingMessageIds, out var pendingCleanupId);
        if (outcome.Goal is not null)
        {
            currentGoal = outcome.Goal;
        }

        CliCommandHandlers.RenderGoalAbandonOutcome(command, outcome, committedKernel, workspace, hooks,
            pendingMessageIds is null ? null : () => DeliverCommittedGoalLifecycleEvents(
                (IOrchestratorStateOutboxRepository)stateRepository, workspace, goalId, GoalStatus.Cancelled, pendingMessageIds),
            pendingCleanupId is null ? null : () => DeliverCommittedGoalAbandonCleanup(
                (IOrchestratorStateOutboxRepository)stateRepository, workspace, goalId, outcome.Goal!.Status,
                pendingCleanupId, committedKernel!, hooks));
        return outcome.ShouldSave;
    }

    internal static CliCommandHandlers.GoalLifecycleTransitionOutcome ExecuteGoalAbandonApplication(
        CliCommandHandlers.GoalAbandonCommand command,
        GoalId goalId,
        ITransactionalOrchestratorStateRepository stateRepository,
        OrchestratorWorkspace workspace,
        GoalWorktreeCleanupHooks hooks) =>
        ExecuteGoalAbandonApplication(command, goalId, stateRepository, workspace, hooks, out _, out _, out _);

    private static CliCommandHandlers.GoalLifecycleTransitionOutcome ExecuteGoalAbandonApplication(
        CliCommandHandlers.GoalAbandonCommand command,
        GoalId goalId,
        ITransactionalOrchestratorStateRepository stateRepository,
        OrchestratorWorkspace workspace,
        GoalWorktreeCleanupHooks hooks,
        out AgentOrchestratorKernel? committedKernel,
        out IReadOnlyList<string>? pendingMessageIds,
        out string? pendingCleanupId)
    {
        pendingMessageIds = null;
        pendingCleanupId = null;
        if (!command.Confirmed)
        {
            var snapshot = stateRepository.LoadGoalAsync(goalId).GetAwaiter().GetResult()
                ?? throw new KeyNotFoundException($"Goal '{goalId.Value}' was not found.");
            committedKernel = RestoreGoalExactly(snapshot);
            return CliCommandHandlers.ApplyGoalAbandonWithoutRendering(
                command, committedKernel, goalId, workspace, hooks);
        }

        return TransactGoalAbandonWithOutbox(stateRepository, goalId, command.Reason,
            kernel => CliCommandHandlers.ApplyGoalAbandonWithoutRendering(command, kernel, goalId, workspace, hooks),
            out committedKernel, out pendingMessageIds, out pendingCleanupId);
    }

    private static CliCommandHandlers.GoalLifecycleTransitionOutcome TransactGoalAbandonWithOutbox(
        ITransactionalOrchestratorStateRepository repository, GoalId goalId, string reason,
        Func<AgentOrchestratorKernel, CliCommandHandlers.GoalLifecycleTransitionOutcome> apply,
        out AgentOrchestratorKernel? committedKernel, out IReadOnlyList<string>? pendingMessageIds, out string? pendingCleanupId)
    {
        pendingMessageIds = null;
        pendingCleanupId = null;
        if (repository is not IOrchestratorStateOutboxRepository)
            return TransactGoalSnapshotTransition(repository, "cli:abandon-goal", goalId, apply, out committedKernel);

        try
        {
            var committed = repository.TransactGoalStateWithOutboxAsync("cli:abandon-goal", goalId, (state, _) =>
            {
                if (state is null) throw new KeyNotFoundException($"Goal '{goalId.Value}' was not found.");
                var kernel = RestoreGoalExactly(state.Goal);
                var result = apply(kernel);
                var updated = GoalLifecycleBatch.Export(kernel, state, ref result);
                var lifecycle = GoalLifecycleBatch.Messages(result);
                var cleanup = result.ShouldSave ? GoalAbandonAfterCommitOutbox.CreateMessage(goalId,
                    reason.Trim(),
                    result.CommittedTimelineEvent?.OccurredAt ?? DateTimeOffset.UtcNow,
                    result.LiveDispatches is { Count: > 0 }, lifecycle.LastOrDefault()?.Id) : null;
                var messages = lifecycle.ToList();
                if (cleanup is not null) messages.Add(cleanup);
                return Task.FromResult((result.ShouldSave, (GoalStateSnapshot?)updated,
                    (Outcome: result, Kernel: kernel, MessageIds: lifecycle.Select(message => message.Id).ToArray(), CleanupId: cleanup?.Id),
                    (IReadOnlyList<OrchestratorStateOutboxMessage>)messages));
            }).GetAwaiter().GetResult();
            committedKernel = committed.Kernel;
            pendingMessageIds = committed.MessageIds;
            pendingCleanupId = committed.CleanupId;
            return committed.Outcome;
        }
        catch (GoalTransactionConflictException)
        {
            committedKernel = null;
            return new(CliCommandHandlers.GoalLifecycleTransitionDisposition.ConflictExhausted, goalId, ObservedStatus: null);
        }
    }
}
