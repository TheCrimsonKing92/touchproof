using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static partial class CliPersistentStateRunner
{
    private static bool ExecuteGoalCancelTransition(
        IReadOnlyList<string> args,
        ITransactionalOrchestratorStateRepository stateRepository,
        OrchestratorWorkspace workspace,
        ref Goal? currentGoal)
    {
        var command = CliCommandHandlers.PrepareGoalCancelCommand(args);
        var currentGoalId = currentGoal?.Id;
        var goalId = ResolveSingleGoalCommandGoalId(stateRepository, currentGoalId?.Value, command.GoalSelector);
        var outcome = ExecuteGoalCancelApplication(command, goalId, currentGoalId, stateRepository, out var pendingMessageIds);
        if (outcome.Goal is not null)
        {
            currentGoal = outcome.Goal;
        }

        CliCommandHandlers.RenderGoalCancelOutcome(outcome, workspace,
            pendingMessageIds is null ? null : () =>
            {
                foreach (var id in pendingMessageIds)
                    DeliverCommittedGoalCancelEvent((IOrchestratorStateOutboxRepository)stateRepository, workspace, goalId, id);
            });
        return outcome.ShouldSave;
    }

    internal static CliCommandHandlers.GoalLifecycleTransitionOutcome ExecuteGoalCancelApplication(
        CliCommandHandlers.GoalCancelCommand command,
        GoalId goalId,
        GoalId? currentGoalId,
        ITransactionalOrchestratorStateRepository stateRepository) =>
        ExecuteGoalCancelApplication(command, goalId, currentGoalId, stateRepository, out _);

    private static CliCommandHandlers.GoalLifecycleTransitionOutcome ExecuteGoalCancelApplication(
        CliCommandHandlers.GoalCancelCommand command,
        GoalId goalId,
        GoalId? currentGoalId,
        ITransactionalOrchestratorStateRepository stateRepository,
        out IReadOnlyList<string>? pendingMessageIds) =>
        TransactLifecycleBatch(stateRepository, "cli:cancel-goal", goalId,
            kernel => CliCommandHandlers.ApplyGoalCancelWithoutRendering(command, kernel, goalId, currentGoalId),
            out _, out pendingMessageIds);
}
