using Mcg.AgentOrchestrator.App.CostControl;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

// Lifecycle commands span creation and external work. No state write transaction may
// enclose that work: native admission reads the committed graph on another connection.
internal static class CliLifecycleGoalExecution
{
    internal static bool IsCommand(IReadOnlyList<string> args) => args.Count > 0 &&
        (args[0].Equals("lifecycle-goal", StringComparison.OrdinalIgnoreCase) ||
         args[0].Equals("lifecycle-simple-goal", StringComparison.OrdinalIgnoreCase));

    internal static string ResolveObjective(IReadOnlyList<string> parts, string commandName)
    {
        var usage = $"{commandName} <objective> --confirm-batch-start [{SubscriptionPromptCostGuard.CliConfirmationFlag}]";
        CliArgumentParser.RequirePartCount(parts, 2, usage);
        if (!CliCommandHandlers.HasCliConfirmation(parts, "--confirm-batch-start"))
            throw new InvalidOperationException($"{commandName} requires --confirm-batch-start because it starts worker processes.");
        if (!CliCommandHandlers.HasCliConfirmation(parts, SubscriptionPromptCostGuard.CliConfirmationFlag))
            throw new InvalidOperationException($"{commandName} requires {SubscriptionPromptCostGuard.CliConfirmationFlag} because it can start large paid subscription prompts.");

        var objective = parts[1].Trim();
        if (string.IsNullOrWhiteSpace(objective))
            throw new ArgumentException($"Usage: {usage}");

        return objective;
    }

    internal static bool Execute(
        IReadOnlyList<string> args,
        ITransactionalOrchestratorStateRepository repository,
        OrchestratorWorkspace workspace,
        ref IReadOnlyList<AgentDefinition> agents,
        IModelProviderRegistry providers,
        ref WorkerProfileCatalog profiles,
        ref Goal? currentGoal,
        Func<AgentOrchestratorKernel, Action<AgentOrchestratorKernel>, CliExecutionContext>? createContext = null)
    {
        var kernel = repository.LoadAsync().GetAwaiter().GetResult();
        var baselines = kernel.ExportSnapshot().Goals.ToDictionary(goal => goal.Id, StringComparer.Ordinal);
        // Reuse the existing scoped creation and baseline-aware progress owners. In
        // particular, do not use the generic outside-transaction raw SaveAsync path.
        var save = CliCommandCheckpoint.CreateSave(repository, workspace, kernel, baselines);
        void Persist(AgentOrchestratorKernel checkpoint) => save(checkpoint);
        var selectedId = currentGoal?.Id;
        var selected = kernel.Goals.FirstOrDefault(goal => goal.Id == selectedId);
        var cleanup = WorktreeCleanupContext.Load(attentionStoreDirectory: workspace.OrchestratorDirectory);
        var writer = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory,
            kernel: kernel, integrationBranch: workspace.IntegrationBranch);
        var creationWriter = new DeferredGoalLifecycleEventWriter();
        kernel.SetEventWriter(createContext is null ? creationWriter : writer);
        kernel.SetCandidatePatchEquivalence(new GoalWorktreeCandidatePatchEquivalence(
            workspace.ExecutionDirectory, workspace.IntegrationBranch));
        var context = createContext?.Invoke(kernel, Persist) ?? new CliExecutionContext(
            kernel, workspace, providers, agents, profiles, selected,
            reloadKernel: () => repository.LoadAsync().GetAwaiter().GetResult(), persistKernel: Persist)
        {
            EventWriter = creationWriter,
            CommitLifecycleCreation = CommitCreation,
            CleanupContext = cleanup,
            AcceptanceVerifier = new GoalAcceptanceVerifier(
                CrosswalkExecutableComposition.ForProcess,
                cleanup.Hooks.BuildStorageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot(),
                workspace.OrchestratorDirectory)
        };
        try
        {
            var changed = CliCommandHandlers.Execute(args, context);
            if (changed) Persist(context.Kernel);
            return changed;
        }
        finally
        {
            agents = context.Agents;
            profiles = context.WorkerProfiles;
            currentGoal = context.CurrentGoal is { } target ? context.Kernel.GetGoal(target.Id) : null;
        }

        void CommitCreation(Goal goal, string? epicId)
        {
            if (epicId is null)
            {
                Persist(kernel);
            }
            else
            {
                var delivery = GoalCreationSideEffectDelivery.CreateMessage(goal.Id, [], creationWriter.SnapshotEffects(), epicId);
                save(kernel, (goal.Id, epicId, delivery));
                try
                {
                    GoalCreationSideEffectDelivery.DeliverPending((IOrchestratorStateOutboxRepository)repository, workspace, kernel, goal.Id);
                }
                catch (Exception ex)
                {
                    throw GoalCreationSideEffectDelivery.Incomplete(goal.Id, ex);
                }
            }

            creationWriter.CompleteDeliveryTo(writer);
        }
    }
}
