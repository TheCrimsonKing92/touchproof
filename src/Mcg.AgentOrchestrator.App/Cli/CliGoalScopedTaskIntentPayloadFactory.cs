using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliGoalScopedTaskIntentPayloadFactory
{
    internal static object Create(
        CliCommandHandlers.GoalScopedTaskMutationCommand command,
        OperatorActorKind actorKind,
        OrchestratorWorkspace workspace,
        Goal goal,
        TaskSpec task) => command.Command switch
        {
            OperatorIntentVerbs.Progress => CliProgressOperatorIntentPayloadFactory.Create(command, actorKind, workspace.RootDirectory),
            OperatorIntentVerbs.Retry => BuildRetryPayload(command),
            OperatorIntentVerbs.VerifyManual => command.ManualVerification is { } manual
                ? new ManualVerificationOperatorIntentPayload(Request: new ManualVerificationRequest(
                    manual.ExitCode == 0,
                    manual.ExitCode == 0 ? manual.AuthoritativeStandardOutput : manual.AuthoritativeStandardError,
                    manual.WorkingDirectory))
                : throw new InvalidOperationException("Prepared verify-manual command is missing verification evidence."),
            OperatorIntentVerbs.Adjudicate => CliCommandHandlers.BuildAdjudicationPayload(command, workspace, goal, task),
            _ => throw new InvalidOperationException(
                $"Goal-scoped mutation '{command.Command}' is not backed by the operator intent inbox.")
        };

    private static RetryOperatorIntentPayload BuildRetryPayload(CliCommandHandlers.GoalScopedTaskMutationCommand command)
    {
        command.RetryPolicy.ThrowIfDisallowed(AutonomyAction.Retry, OperatorIntentVerbs.Retry);
        return new RetryOperatorIntentPayload(
            command.Text ?? throw new InvalidOperationException("Prepared retry command is missing text."),
            command.RetryRoundKind,
            command.RetryPolicy.Name,
            command.RetryCause);
    }
}
