using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class IntentOnlyAttentionRoute
{
    internal static bool Execute(
        IReadOnlyList<string> args,
        ITransactionalOrchestratorStateRepository stateRepository,
        OrchestratorWorkspace workspace,
        ref IReadOnlyList<AgentDefinition> agents,
        IModelProviderRegistry providers,
        ref WorkerProfileCatalog workerProfiles,
        ref Goal? currentGoal,
        Func<AgentOrchestratorKernel, string?, Goal?> resolveCurrentGoal,
        Func<AgentOrchestratorKernel> reloadWholeState)
    {
        bool changed;
        if (args[1].Equals("answer", StringComparison.OrdinalIgnoreCase))
        {
            CliCommandHelp.ValidateGoalCreationOptions(args);
            if (CliCommandHelp.TryPrintStartupHelp(args))
                return false;
            CliCommandHelp.ThrowIfInvalidFlags(args);

            var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            var answerAgents = agents;
            var answerProfiles = workerProfiles;
            var answerCurrentGoal = currentGoal;
            try
            {
                changed = CliCommandHandlers.HandleAttentionAnswer(args, store, (prefix, globalClarification) =>
                {
                    var bounded = TryLoadBoundedAnswerKernel(stateRepository, workspace.SqliteStatePath,
                        prefix, globalClarification);
                    var kernel = bounded ?? reloadWholeState();
                    var currentGoalId = answerCurrentGoal?.Id;
                    answerCurrentGoal = bounded is null
                        ? resolveCurrentGoal(kernel, currentGoalId?.Value)
                        : kernel.Goals.FirstOrDefault(goal => goal.Id == currentGoalId) ?? answerCurrentGoal;
                    return new CliExecutionContext(kernel, workspace, providers, answerAgents, answerProfiles, answerCurrentGoal);
                });
            }
            finally
            {
                currentGoal = answerCurrentGoal;
            }
        }
        else
        {
            var kernel = reloadWholeState();
            currentGoal = resolveCurrentGoal(kernel, currentGoal?.Id.Value);
            changed = CliCommandDispatcher.ExecuteCommand(args, kernel, workspace, ref agents, providers,
                ref workerProfiles, ref currentGoal, reloadWholeState);
        }

        if (changed)
            throw new InvalidOperationException(
                $"'{args[0]} {args[1]}' reported a state change on the intent-only route; nothing was saved.");

        return false;
    }

    private static AgentOrchestratorKernel? TryLoadBoundedAnswerKernel(
        IOrchestratorStateQueries queries, string workspaceStatePath, string prefix, CollaborationItem? globalClarification)
    {
        var statePath = queries is SqliteOrchestratorStateRepository sqlite
            ? AttentionAnswerDatabasePath(sqlite)
            : workspaceStatePath;
        if (prefix.Length == 0 || !File.Exists(statePath))
            return null;

        try
        {
            var (rows, matchingGoals, matchingRequestIds) = CliInvocationPhases.Measure("goal-prefix-resolution", () =>
            {
                var goalRows = queries.ListGoalIdStatusesAsync().GetAwaiter().GetResult();
                var goals = goalRows.Where(row => row.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
                return (goalRows, goals, ReadAttentionAnswerRequestIds(statePath, prefix));
            });
            var matchingWaits = CliInvocationPhases.Measure("open-human-waits", () =>
                queries.ListOpenHumanInputRequestsAsync().GetAwaiter().GetResult()
                    .Where(wait => wait.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToArray());

            // The whole-state resolver also sees completed requests and their ordering in ambiguity messages.
            if (!matchingRequestIds.SetEquals(matchingWaits.Select(wait => wait.Id)) ||
                matchingWaits.Length > 1 || (matchingWaits.Length == 0 && matchingGoals.Length != 1))
                return null;

            var targetGoalId = matchingWaits.Length == 1 ? matchingWaits[0].GoalId : matchingGoals[0].Id;
            if (globalClarification is not null)
            {
                var owners = rows.Where(row => string.Equals(row.Id, globalClarification.GoalId,
                    StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (owners.Length != 1)
                    return null;
                targetGoalId = owners[0].Id;
            }

            var goalId = new GoalId(targetGoalId);
            var kernel = CliInvocationPhases.Measure("goal-load",
                () => queries.LoadGoalsAsync([goalId]).GetAwaiter().GetResult());
            if (kernel.Goals.Count != 1 || kernel.Goals.Single().Id != goalId)
                return null;

            // The selected load includes that goal's open and completed requests. Verify the earlier
            // lookup still agrees before relying on it for the handler's resolution precedence.
            if (globalClarification is null &&
                !matchingRequestIds.SetEquals(kernel.HumanInputRequests
                    .Where(request => !request.IsCompleted &&
                        request.Id.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(request => request.Id.Value)))
                return null;

            return kernel;
        }
        catch (Exception error) when (error is NotSupportedException or SqliteException)
        {
            return null;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_dbPath")]
    private static extern ref string AttentionAnswerDatabasePath(SqliteOrchestratorStateRepository repository);

    private static HashSet<string> ReadAttentionAnswerRequestIds(string statePath, string prefix)
    {
        using var connection = StateDbConnectionFactory.Open(statePath, StateDbConnectionProfile.QueryOnlyRead);
        connection.CreateFunction<string, string, bool>("attention_prefix_matches",
            (id, value) => id.StartsWith(value, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM human_input_requests WHERE attention_prefix_matches(id, $prefix)";
        command.Parameters.AddWithValue("$prefix", prefix);
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    internal static void EnqueueAnswer(OrchestratorWorkspace workspace, OperatorIntentRecord intent,
        string goalId, bool emitAgentReadEnvelope, int? waitSeconds)
    {
        var intentStore = SqliteOperatorIntentStore.ForDirectories(
            workspace.OrchestratorDirectory, workspace.LogDirectory);
        var persisted = CliInvocationPhases.Measure("intent-enqueue",
            () => intentStore.EnqueueAsync(intent).GetAwaiter().GetResult());
        OperatorIntentSubmissionOutput.PrintAnswer(persisted, workspace.OrchestratorDirectory, goalId, emitAgentReadEnvelope);
        var exitCode = OperatorIntentSubmissionWait.RunIfRequested(persisted.Id, intentStore, Console.Out, waitSeconds);
        if (exitCode != 0)
            throw new CliExitException(exitCode);
    }
}
