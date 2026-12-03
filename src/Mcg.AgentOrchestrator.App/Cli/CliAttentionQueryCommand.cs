using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliAttentionQueryCommand
{
    internal static bool IsAttentionQueryCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0].Equals("attention", StringComparison.OrdinalIgnoreCase) &&
        (args.Count == 1 ||
         (args.Count == 2 && args[1].Equals("list", StringComparison.OrdinalIgnoreCase)) ||
         (args.Count > 1 && args[1].Equals("show", StringComparison.OrdinalIgnoreCase))) &&
        !CliCommandHelp.IsCommandSpecificHelp(args);

    internal static bool TryExecute(
        IReadOnlyList<string> args,
        IOrchestratorStateQueries stateQueries,
        OrchestratorWorkspace workspace,
        IModelProviderRegistry providers,
        ref IReadOnlyList<AgentDefinition> agents,
        ref WorkerProfileCatalog workerProfiles,
        ref Goal? currentGoal,
        ICollaborationItemStore? collaboration = null)
    {
        var itemsDb = Path.Combine(workspace.OrchestratorDirectory, "collaboration-items.db");
        if (!File.Exists(itemsDb))
            return false;

        if (args.Count == 1 || args[1].Equals("list", StringComparison.OrdinalIgnoreCase))
            return TryExecuteSelective(args, stateQueries, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal, collaboration);

        var routed = AttentionShowReadRoute.TryExecute(args, stateQueries, workspace, providers,
            ref agents, ref workerProfiles, ref currentGoal, collaboration);
        if (routed is not null)
            return routed.Value;

        var metadata = CliInvocationPhases.Measure("goal-metadata",
            () => stateQueries.ListGoalMetadataAsync().GetAwaiter().GetResult());
        if (metadata.Any(goal =>
                goal.Status.Equals(nameof(GoalStatus.Parked), StringComparison.OrdinalIgnoreCase)))
            return false;

        var ids = metadata.Select(goal => new GoalId(goal.Id)).ToArray();
        var kernel = ids.Length == 0
            ? new AgentOrchestratorKernel()
            : CliInvocationPhases.Measure("goal-load", () => stateQueries.LoadGoalsAsync(ids).GetAwaiter().GetResult());
        if (kernel.Goals.Count != metadata.Count || kernel.Goals.Any(goal => goal.Status == GoalStatus.Parked))
            return false;

        using var phase = CliInvocationPhases.Start("render");
        CliReadOnlyQueryExecutor.Execute(args, kernel, workspace, providers,
            ref agents, ref workerProfiles, ref currentGoal);
        return true;
    }

    private static bool TryExecuteSelective(
        IReadOnlyList<string> args,
        IOrchestratorStateQueries stateQueries,
        OrchestratorWorkspace workspace,
        IModelProviderRegistry providers,
        ref IReadOnlyList<AgentDefinition> agents,
        ref WorkerProfileCatalog workerProfiles,
        ref Goal? currentGoal,
        ICollaborationItemStore? collaboration)
    {
        var metadata = CliInvocationPhases.Measure("goal-metadata",
            () => stateQueries.ListGoalMetadataAsync().GetAwaiter().GetResult());
        IReadOnlyList<HumanInputRequestSnapshot> openWaits;
        try
        {
            openWaits = CliInvocationPhases.Measure("open-human-waits",
                () => stateQueries.ListOpenHumanInputRequestsAsync().GetAwaiter().GetResult());
        }
        catch (NotSupportedException)
        {
            return false;
        }

        var store = collaboration ?? CollaborationItemStore.OpenExisting(workspace.OrchestratorDirectory);
        var storedItems = CliInvocationPhases.Measure("collaboration-items",
            () => store.ListAsync().GetAwaiter().GetResult());
        var attentionQueue = CliInvocationPhases.Measure("attention-queue",
            () => store.GetAttentionQueueAsync().GetAwaiter().GetResult());
        var projection = CliInvocationPhases.Measure("attention-projection",
            () => stateQueries.ReadAttentionProjectionAsync().GetAwaiter().GetResult());
        var dutyIds = CliInvocationPhases.Measure("post-landing-duty-goal-ids",
            () => AttentionReadGoalSelection.ReadPostLandingDutyGoalIds(stateQueries, metadata, projection));
        if (dutyIds is null)
            return false;
        var selection = AttentionReadGoalSelection.Select(metadata, openWaits, storedItems, attentionQueue, dutyIds);
        if (selection.Decline)
            return false;

        var kernel = selection.GoalIds.Count == 0
            ? new AgentOrchestratorKernel()
            : CliInvocationPhases.Measure("goal-load",
                () => stateQueries.LoadGoalsAsync(selection.GoalIds).GetAwaiter().GetResult());
        if (kernel.Goals.Count != selection.GoalIds.Count || kernel.Goals.Any(goal => goal.Status == GoalStatus.Parked))
            return false;

        using (CliInvocationPhases.Start("render"))
            CliReadOnlyQueryExecutor.Execute(args, kernel, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal);
        var costGoalOutcomes = CliInvocationPhases.Measure("cost-goal-outcomes", () => CostGoalOutcomeAttentionView.Read(
            metadata.Where(goal => goal.Status.Equals(nameof(GoalStatus.Completed), StringComparison.OrdinalIgnoreCase))
                .Select(goal => goal.Id),
            workspace.OrchestratorDirectory));
        CostGoalOutcomeAttentionView.Print(Console.Out, costGoalOutcomes);
        return true;
    }
}
