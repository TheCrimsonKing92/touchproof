using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliProfileDispatchCommand
{
    internal static bool Execute(IReadOnlyList<string> parts, CliExecutionContext context, TaskSpec task,
        WorkerProfile profile, Action<Goal, TaskSpec> launch)
    {
        var goal = context.CurrentGoal!;
        try
        {
            var confirmStart = CliCommandHandlers.HasCliConfirmation(parts, "--confirm-dispatch-start");
            var availability = confirmStart
                ? ProviderAvailabilityResolver.ForWorkspace(context.Workspace, context.WorkerProfiles)
                : null;
            var dispatch = new GoalDispatchOperations().ProfileDispatchTask(context.Kernel, context.Workspace,
                goal, task, profile, context.Agents, context.Providers, providerAvailability: availability);
            Console.WriteLine($"Prompt: {dispatch.PromptPath}");
            TaskTextView.PrintTask(goal, task);
            if (confirmStart)
                launch(goal, task);
            return true;
        }
        catch (ProviderUnavailableDispatchException hold)
        {
            ReadyBlockedDiagnosticsEmitter.Emit([hold.Diagnostic]);
            return true;
        }
        catch (InvalidOperationException error) when (!error.Message.StartsWith("SPEC_REFINEMENT_PENDING", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Goal '{goal.Id.Value[..8]}' task {TaskDisplayNumber.Resolve(goal, task.Id)}: {error.Message}", error);
        }
    }
}
