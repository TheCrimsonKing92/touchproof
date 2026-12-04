using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliTaskQueryCommand
{
    internal static bool TryResolveGoalPrefix(AgentOrchestratorKernel kernel, string idOrPrefix, out Goal? goal)
    {
        var matches = kernel.Goals.Where(candidate => candidate.Id.Value.StartsWith(idOrPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1)
        {
            goal = matches[0];
            return true;
        }

        goal = null;
        return false;
    }

    internal static bool IsTaskQueryCommand(IReadOnlyList<string> args) =>
        args.Count >= 1 &&
        (UsesTaskTargetGrammar(args[0]) ||
         CliProcessLogsQueryCommand.IsCommand(args));

    private static bool UsesTaskTargetGrammar(string verb) =>
        verb.Equals("task", StringComparison.OrdinalIgnoreCase) ||
        verb.Equals("tasks", StringComparison.OrdinalIgnoreCase) ||
        verb.Equals("verifications", StringComparison.OrdinalIgnoreCase);

    internal static Goal ResolveGoalByPrefix(IOrchestratorStateQueries stateQueries, string prefix)
    {
        var metadata = stateQueries.ListGoalMetadataAsync().GetAwaiter().GetResult();
        return ResolveExplicitGoal(LoadGoalMatches(stateQueries, metadata, prefix), prefix);
    }

    internal static void Execute(
        IReadOnlyList<string> args,
        IOrchestratorStateQueries stateQueries,
        OrchestratorWorkspace workspace,
        IModelProviderRegistry providers,
        ref IReadOnlyList<AgentDefinition> agents,
        ref WorkerProfileCatalog workerProfiles,
        ref Goal? currentGoal)
    {
        if (CliProcessLogsQueryCommand.IsCommand(args))
        {
            CliProcessLogsQueryCommand.Execute(args, stateQueries, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal);
            return;
        }

        if (CliCommandHelp.IsCommandSpecificHelp(args))
        {
            ExecuteAgainstKernelAndCommitCurrentGoal(
                args,
                new AgentOrchestratorKernel(),
                workspace,
                providers,
                ref agents,
                ref workerProfiles,
                ref currentGoal,
                currentGoal);
            return;
        }

        // Preserve the dispatcher's validation order: help is handled first, then invalid flags
        // fail before any goal resolution or repository read.
        CliCommandHelp.ThrowIfInvalidFlags(args);
        var metadata = stateQueries.ListGoalMetadataAsync(includeTerminalCreatedAt: true).GetAwaiter().GetResult();
        var target = ResolveTarget(args, stateQueries, metadata, currentGoal);
        ExecuteAgainstKernelAndCommitCurrentGoal(
            target.DispatchArgs,
            target.Kernel,
            workspace,
            providers,
            ref agents,
            ref workerProfiles,
            ref currentGoal,
            target.Goal);
    }

    private static TaskQueryTarget ResolveTarget(
        IReadOnlyList<string> args,
        IOrchestratorStateQueries stateQueries,
        IReadOnlyList<GoalSummary> metadata,
        Goal? currentGoal)
    {
        if (args[0].Equals("tasks", StringComparison.OrdinalIgnoreCase))
            return ResolveTasksTarget(args, stateQueries, metadata, currentGoal);

        if (!UsesTaskTargetGrammar(args[0]))
            return ResolveImplicitTarget(args, stateQueries, metadata, currentGoal);

        if (args.Count > 1 && args[1].Equals("--goal", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count < 4)
                return new TaskQueryTarget(new AgentOrchestratorKernel(), null, args);

            var explicitTarget = LoadGoalMatches(stateQueries, metadata, args[2]);
            var explicitGoal = ResolveExplicitGoal(explicitTarget, args[2]);
            return new TaskQueryTarget(explicitTarget, explicitGoal, args);
        }

        if (!HasInlineGoalPrefixShape(args))
            return ResolveImplicitTarget(args, stateQueries, metadata, currentGoal);

        var inlineKernel = LoadGoalMatches(stateQueries, metadata, args[1]);
        if (inlineKernel.Goals.Count == 1)
        {
            var inlineGoal = inlineKernel.Goals.Single();
            return new TaskQueryTarget(
                inlineKernel,
                inlineGoal,
                [args[0], "--goal", inlineGoal.Id.Value, .. args.Skip(2)]);
        }

        var implicitTarget = ResolveImplicitTarget(args, stateQueries, metadata, currentGoal);
        var dispatchArgs = implicitTarget.Goal is null
            ? args
            : [args[0], "--goal", implicitTarget.Goal.Id.Value, args[1], .. args.Skip(2)];
        return implicitTarget with { DispatchArgs = dispatchArgs };
    }

    private static TaskQueryTarget ResolveTasksTarget(
        IReadOnlyList<string> args,
        IOrchestratorStateQueries stateQueries,
        IReadOnlyList<GoalSummary> metadata,
        Goal? currentGoal)
    {
        var named = args.Count > 1 && args[1].Equals("--goal", StringComparison.OrdinalIgnoreCase);
        if (named && (args.Count < 3 || string.IsNullOrWhiteSpace(args[2]) || args[2].StartsWith('-')))
            throw new ArgumentException(CliArgumentParser.TaskQueryUsage());

        var positional = args.Count >= 2 && (args.Count - 2) % 2 == 0 &&
            !string.IsNullOrWhiteSpace(args[1]) && !args[1].StartsWith('-') &&
            !CliArgumentParser.IsTaskQueryField(args[1]);
        var filterStart = named ? 3 : positional ? 2 : 1;
        var filters = args.Skip(filterStart).ToArray();
        if (filters.Contains("--goal", StringComparer.OrdinalIgnoreCase) || (named && filters.Length % 2 != 0))
            throw new ArgumentException(CliArgumentParser.TaskQueryUsage());

        if (!named && !positional)
            return ResolveImplicitTarget(args, stateQueries, metadata, currentGoal);

        var prefix = args[filterStart - 1];
        var kernel = LoadGoalMatches(stateQueries, metadata, prefix);
        return new TaskQueryTarget(kernel, ResolveExplicitGoal(kernel, prefix), [args[0], .. filters]);
    }

    private static TaskQueryTarget ResolveImplicitTarget(
        IReadOnlyList<string> args,
        IOrchestratorStateQueries stateQueries,
        IReadOnlyList<GoalSummary> metadata,
        Goal? currentGoal)
    {
        var candidates = metadata
            .Select((goal, index) => (Goal: goal, Index: index))
            .OrderByDescending(candidate => candidate.Goal.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenBy(candidate => candidate.Index)
            .Select(candidate => candidate.Goal)
            .ToList();
        if (currentGoal is not null)
        {
            var current = candidates.FirstOrDefault(goal =>
                goal.Id.Equals(currentGoal.Id.Value, StringComparison.OrdinalIgnoreCase));
            if (current is not null)
            {
                candidates.Remove(current);
                candidates.Insert(0, current);
            }
        }

        foreach (var candidate in candidates)
        {
            var goalId = new GoalId(candidate.Id);
            var kernel = stateQueries.LoadGoalsAsync([goalId]).GetAwaiter().GetResult();
            var goal = kernel.Goals.SingleOrDefault(loaded => loaded.Id == goalId);
            if (goal is not null)
                return new TaskQueryTarget(kernel, goal, args);
        }

        return new TaskQueryTarget(new AgentOrchestratorKernel(), null, args);
    }

    private static AgentOrchestratorKernel LoadGoalMatches(
        IOrchestratorStateQueries stateQueries,
        IReadOnlyList<GoalSummary> metadata,
        string prefix)
    {
        var goalIds = FindGoalMatches(metadata, prefix)
            .Select(summary => new GoalId(summary.Id))
            .ToArray();
        return goalIds.Length == 0
            ? new AgentOrchestratorKernel()
            : stateQueries.LoadGoalsAsync(goalIds).GetAwaiter().GetResult();
    }

    private static Goal ResolveExplicitGoal(AgentOrchestratorKernel kernel, string prefix)
    {
        var matches = kernel.Goals
            .Where(goal => goal.Id.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new KeyNotFoundException($"Goal '{prefix}' was not found."),
            _ => throw new InvalidOperationException($"Goal prefix '{prefix}' is ambiguous.")
        };
    }

    private static GoalSummary[] FindGoalMatches(IReadOnlyList<GoalSummary> metadata, string prefix) =>
        metadata
            .Where(goal => goal.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();

    private static bool HasInlineGoalPrefixShape(IReadOnlyList<string> args) =>
        args.Count > 2 &&
        !args[1].StartsWith("--", StringComparison.Ordinal) &&
        !args[2].StartsWith("--", StringComparison.Ordinal) &&
        (!int.TryParse(args[1], out _) || args[1].Length >= 8);

    private static void ExecuteAgainstKernel(
        IReadOnlyList<string> args,
        AgentOrchestratorKernel commandKernel,
        OrchestratorWorkspace workspace,
        IModelProviderRegistry providers,
        ref IReadOnlyList<AgentDefinition> agents,
        ref WorkerProfileCatalog workerProfiles,
        ref Goal? currentGoal)
    {
        var changed = CliCommandDispatcher.ExecuteCommand(
            args,
            commandKernel,
            workspace,
            ref agents,
            providers,
            ref workerProfiles,
            ref currentGoal);
        if (changed)
        {
            throw new InvalidOperationException(
                "Task query attempted to mutate orchestrator state through its read-only route.");
        }
    }

    private static void ExecuteAgainstKernelAndCommitCurrentGoal(
        IReadOnlyList<string> args,
        AgentOrchestratorKernel commandKernel,
        OrchestratorWorkspace workspace,
        IModelProviderRegistry providers,
        ref IReadOnlyList<AgentDefinition> agents,
        ref WorkerProfileCatalog workerProfiles,
        ref Goal? currentGoal,
        Goal? initialCurrentGoal)
    {
        var commandCurrentGoal = initialCurrentGoal;
        ExecuteAgainstKernel(
            args,
            commandKernel,
            workspace,
            providers,
            ref agents,
            ref workerProfiles,
            ref commandCurrentGoal);
        currentGoal = commandCurrentGoal;
    }

    private sealed record TaskQueryTarget(
        AgentOrchestratorKernel Kernel,
        Goal? Goal,
        IReadOnlyList<string> DispatchArgs);
}
