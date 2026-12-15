using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliWorkerDispatchPreparation
{
    internal static bool Prepare(IReadOnlyList<string> parts, CliExecutionContext context)
    {
        CliArgumentParser.RequirePartCount(parts, 4, "worker-dispatch <task-number> <worker-name> <command-template>");
        var goal = context.CurrentGoal = OrchestratorEntityResolver.RequireGoal(context.CurrentGoal);
        var task = OrchestratorEntityResolver.GetTaskByDisplayNumber(goal, parts[1]);
        var workerExecutionDirectory = CliGoalWorkerDirectory.Resolve(context);
        if (task.RequiredRole != AgentRole.Researcher || goal.RefinedSpec is not null)
            GoalDispatchOperations.EnsureRefinedForSpecConsumer(context.Kernel, context.Workspace, context.Providers, goal);

        var workerTools = ResolveWorkerTools(context, task);
        var briefSource = context.Kernel.BuildTaskBriefSource(goal.Id, task.Id, workingDirectory: workerExecutionDirectory,
            workerToolsAvailable: workerTools is not null);
        var brief = briefSource.ProjectLegacyMarkedTextV1();
        var preparation = WorkerCommandTemplate.Prepare(brief, parts[2], parts[3], context.Workspace.PromptDirectory,
            WorkerProfileDispatcher.BuildDispatchVariables(task.RequiredRole, workerExecutionDirectory, null));
        context.Kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord(parts[2], preparation.Command,
            workerExecutionDirectory, DateTimeOffset.UtcNow, PromptCharacterCount: preparation.PromptCharacterCount,
            FindingContractVersion: AgentOutputDirectives.GetFindingContractVersion(briefSource, brief),
            WorkerToolsDirectory: workerTools,
            ReviewerIntegrationBranch: task.RequiredRole == AgentRole.Reviewer ? context.Workspace.IntegrationBranch : null));
        PrerequisiteEvidenceTrimNote.RecordIfTrimmed(context.Kernel, goal.Id, task.Id, brief);
        Console.WriteLine($"Prompt: {preparation.PromptPath}");
        TaskTextView.PrintTask(goal, task);
        return true;
    }

    internal static void RecordCommandDispatch(CliExecutionContext context, TaskSpec task, string workerName, string command)
    {
        var dispatch = new TaskDispatchRecord(workerName, command, CliGoalWorkerDirectory.Resolve(context), DateTimeOffset.UtcNow,
            WorkerToolsDirectory: ResolveWorkerTools(context, task),
            ReviewerIntegrationBranch: task.RequiredRole == AgentRole.Reviewer ? context.Workspace.IntegrationBranch : null);
        context.Kernel.RecordTaskDispatch(context.CurrentGoal!.Id, task.Id, dispatch);
    }

    internal static (Goal Goal, TaskSpec Task) RefreshBeforeLaunch(
        CliExecutionContext context, Goal goal, TaskSpec task, ProviderAvailabilityResolver availability)
    {
        new GoalDispatchOperations().RefreshPreparedDispatchBeforeStart(
            context.Kernel, context.Workspace, goal, task, context.Agents, context.WorkerProfiles,
            context.Providers, providerAvailability: availability);
        return (context.Kernel.GetGoal(goal.Id), context.Kernel.GetTask(goal.Id, task.Id));
    }

    private static string? ResolveWorkerTools(CliExecutionContext context, TaskSpec task) =>
        GoalDispatchOperations.CreateWorkerToolsInstaller(OrchestratorHome.ResolveForLaunch(context.Workspace.ExecutionDirectory))
            ?.ResolveForDispatch(context.Kernel, context.CurrentGoal!.Id, task);
}
