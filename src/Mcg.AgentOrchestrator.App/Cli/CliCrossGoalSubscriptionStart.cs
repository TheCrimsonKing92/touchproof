using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliCrossGoalSubscriptionStart
{
    internal static SubscriptionStartResult? StartBatch(
        CliExecutionContext context,
        Goal goal,
        ProviderAvailabilityResolver providerAvailability,
        bool costConfirmed,
        HashSet<string> providersStartedInCrossGoalBatch,
        List<string> failures,
        GoalDrainPolicy? drainPolicy = null)
    {
        var risk = SubscriptionPromptCostGuard.EvaluateReadySubscriptionStart(
            goal, context.Agents, context.WorkerProfiles,
            task => WorkerProfileDispatcher.EstimateSubscriptionPromptCharacters(context.Kernel, goal, task, context.Agents));
        if (SubscriptionPromptCostGuard.GetConfirmationFailure(risk, costConfirmed) is { } refusal)
        {
            failures.Add($"goal={goal.Id.Value[..8]} {refusal}");
            return null;
        }

        var beforeStart = costConfirmed ? null : context.Kernel.ExportGoalSnapshot(goal.Id);
        try
        {
            var result = new GoalDispatchOperations().StartSubscriptionReadyTasks(
                context.Kernel, context.Workspace, goal, context.Agents, context.WorkerProfiles, context.Providers,
                providerAvailability: providerAvailability, drainPolicy: drainPolicy, paidPromptCostConfirmed: costConfirmed,
                providersStartedInCrossGoalBatch: providersStartedInCrossGoalBatch);
            foreach (var started in result.Processes.Tasks)
            {
                var dispatch = started.LastDispatch!;
                if (GoalDispatchOperations.ResolveDispatchProvider(dispatch.WorkerName, dispatch.ProviderName) is { } provider)
                    providersStartedInCrossGoalBatch.Add(provider);
            }
            if (context.CurrentGoal?.Id == goal.Id)
                context.CurrentGoal = context.Kernel.GetGoal(goal.Id);

            return result;
        }
        catch (PreparedSubscriptionConfirmationRequiredException refusalAfterPreparation) when (beforeStart is not null)
        {
            // Preparation changes the assignment and dispatch before costing the replacement.
            // Restore this goal so the command can commit earlier goals whose workers already started.
            context.Kernel.ReplaceGoalWithSnapshot(beforeStart);
            if (context.CurrentGoal?.Id == goal.Id)
                context.CurrentGoal = context.Kernel.GetGoal(goal.Id);

            failures.Add($"goal={goal.Id.Value[..8]} {refusalAfterPreparation.Message}");
            return null;
        }
    }
}
