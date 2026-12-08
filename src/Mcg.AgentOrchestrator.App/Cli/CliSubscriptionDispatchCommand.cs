using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliSubscriptionDispatchCommand
{
    internal static bool Execute(IReadOnlyList<string> parts, CliExecutionContext context, TaskSpec task,
        Action<Goal, TaskSpec> launch)
    {
        var goal = context.CurrentGoal!;
        try
        {
            var overrideProfile = CliCommandHandlers.GetFlagValue(parts, "--subscription");
            var overrideModel = CliCommandHandlers.GetFlagValue(parts, "--subscription-model");
            var overrideReasoning = CliCommandHandlers.GetFlagValue(parts, "--subscription-reasoning");
            var modelOverride = overrideProfile is not null || overrideModel is not null || overrideReasoning is not null
                ? new DispatchModelOverride(overrideProfile, overrideModel, overrideReasoning)
                : null;
            var allowGitReference = CliCommandHandlers.HasCliConfirmation(parts, "--allow-git-reference");
            var confirmStart = CliCommandHandlers.HasCliConfirmation(parts, "--confirm-dispatch-start");
            var availability = confirmStart
                ? ProviderAvailabilityResolver.ForWorkspace(context.Workspace, context.WorkerProfiles)
                : null;
            var dispatch = new GoalDispatchOperations().SubscriptionDispatchTask(
                context.Kernel, context.Workspace, goal, task, context.Agents, context.WorkerProfiles,
                modelOverride, allowGitReference, context.Providers, providerAvailability: availability);
            goal = context.Kernel.GetGoal(goal.Id);
            context.CurrentGoal = goal;
            Console.WriteLine($"Profile: {dispatch.Task.LastDispatch?.WorkerName}");
            Console.WriteLine($"Prompt: {dispatch.PromptPath}");
            TaskTextView.PrintTask(goal, dispatch.Task);
            if (confirmStart)
                launch(goal, dispatch.Task);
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
