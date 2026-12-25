using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class AttentionShowReadRoute
{
    internal static bool? TryExecute(
        IReadOnlyList<string> args,
        IOrchestratorStateQueries stateQueries,
        OrchestratorWorkspace workspace,
        IModelProviderRegistry providers,
        ref IReadOnlyList<AgentDefinition> agents,
        ref WorkerProfileCatalog workerProfiles,
        ref Goal? currentGoal,
        ICollaborationItemStore? collaboration = null)
    {
        if (args.Count < 2 || !args[0].Equals("attention", StringComparison.OrdinalIgnoreCase) ||
            !args[1].Equals("show", StringComparison.OrdinalIgnoreCase))
            return null;

        string? prefix;
        if (args.Count == 2)
            prefix = null;
        else if (args.Count == 3)
            prefix = args[2];
        else if (args.Count == 4 && args[2].Equals("--goal", StringComparison.OrdinalIgnoreCase))
            prefix = args[3];
        else
            return null;
        if (args.Count > 2 && (string.IsNullOrWhiteSpace(prefix) || prefix.StartsWith("--", StringComparison.Ordinal)))
            return null;

        IReadOnlyList<GoalId> selectedIds;
        if (prefix is null)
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
                return null;
            }

            var store = collaboration ?? CollaborationItemStore.OpenExisting(workspace.OrchestratorDirectory);
            var attentionQueue = CliInvocationPhases.Measure("attention-queue",
                () => store.GetAttentionQueueSummaryAsync().GetAwaiter().GetResult());
            var projection = CliInvocationPhases.Measure("attention-projection",
                () => stateQueries.ReadAttentionProjectionAsync(
                    new AttentionProjectionReadOptions(IncludeGateEvidence: false), CancellationToken.None).GetAwaiter().GetResult());
            var dutyIds = CliInvocationPhases.Measure("post-landing-duty-goal-ids",
                () => AttentionReadGoalSelection.ReadPostLandingDutyGoalIds(stateQueries, metadata, projection));
            if (dutyIds is null)
                return false;
            var selection = AttentionReadGoalSelection.SelectFromQueueSummaries(metadata, openWaits, attentionQueue, dutyIds);
            if (selection.Decline)
                return false;
            selectedIds = selection.GoalIds;
        }
        else
        {
            var matches = CliInvocationPhases.Measure("goal-prefix-resolution",
                () => ReadPrefixMatches(stateQueries, prefix));
            if (matches.Any(goal => goal.Status.Equals(nameof(GoalStatus.Parked), StringComparison.OrdinalIgnoreCase)))
                return false;
            selectedIds = matches.Select(goal => new GoalId(goal.Id)).ToArray();
        }

        IReadOnlyList<GoalId> obligationIds;
        try
        {
            obligationIds = CliInvocationPhases.Measure("gate-obligation-goal-ids",
                () => stateQueries.ListGateTestObligationGoalIdsAsync(prefix is null ? null : selectedIds)
                    .GetAwaiter().GetResult());
        }
        catch (NotSupportedException)
        {
            return null;
        }

        var ids = prefix is null ? selectedIds.Concat(obligationIds).Distinct().ToArray() : selectedIds;
        var loaded = ids.Count == 0
            ? new AgentOrchestratorKernel()
            : CliInvocationPhases.Measure("goal-load", () => (prefix is null
                ? stateQueries.LoadGoalsAsync(ids)
                : stateQueries.LoadAttentionShowGoalsAsync(ids)).GetAwaiter().GetResult());
        var obligationSet = obligationIds.ToHashSet();
        if (loaded.Goals.Count != ids.Count || loaded.Goals.Any(goal => goal.Status == GoalStatus.Parked) ||
            loaded.Goals.Any(goal => goal.GateTestObligations.Count > 0 && !obligationSet.Contains(goal.Id)))
            return false;

        // Selective loading can use id order; evidence blocks must retain the hot-row scan order.
        var loadedIds = loaded.Goals.Select(goal => goal.Id).ToHashSet();
        var orderedIds = obligationIds.Where(loadedIds.Contains)
            .Concat(loaded.Goals.Select(goal => goal.Id).Where(id => !obligationSet.Contains(id)));
        var kernel = AgentOrchestratorKernel.FromSnapshot(new OrchestratorSnapshot(
            orderedIds.Select(loaded.ExportGoalSnapshot).ToArray(),
            loaded.ExportSnapshot().HumanInputRequests));
        if (prefix is null)
        {
            using var phase = CliInvocationPhases.Start("render");
            CliReadOnlyQueryExecutor.Execute(args, kernel, workspace, providers,
                ref agents, ref workerProfiles, ref currentGoal);
        }
        else
        {
            CliCommandHelp.ThrowIfInvalidFlags(args);
            var goal = CliCommandHandlers.ResolveAttentionGoal(kernel, prefix);
            PrintScoped(kernel, goal, workspace, collaboration);
        }
        return true;
    }

    private static IReadOnlyList<(string Id, string Status)> ReadPrefixMatches(
        IOrchestratorStateQueries stateQueries, string prefix)
    {
        if (stateQueries is SqliteOrchestratorStateRepository sqlite)
            return ReadSqlitePrefixMatches(SqliteDatabasePath(sqlite), prefix);

        return stateQueries.ListGoalIdStatusesAsync().GetAwaiter().GetResult()
            .Where(goal => goal.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(goal => (goal.Id, goal.Status))
            .ToArray();
    }

    // Pair the CLI-owned index query with the repository's database, including an injected SQLite source.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_dbPath")]
    private static extern ref string SqliteDatabasePath(SqliteOrchestratorStateRepository repository);

    private static List<(string Id, string Status)> ReadSqlitePrefixMatches(string statePath, string prefix)
    {
        using var connection = StateDbConnectionFactory.Open(statePath, StateDbConnectionProfile.QueryOnlyRead);
        connection.CreateFunction<string, string, bool>("attention_prefix_matches",
            (id, value) => id.StartsWith(value, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        using var command = connection.CreateCommand();
        // Resolve against the covering id index before fetching status from matched goal rows.
        command.CommandText = """
            SELECT id, status
            FROM goals
            WHERE id IN (SELECT id FROM goals WHERE attention_prefix_matches(id, $prefix))
            """;
        command.Parameters.AddWithValue("$prefix", prefix);
        var matches = new List<(string Id, string Status)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            matches.Add((reader.GetString(0), reader.GetString(1)));
        return matches;
    }

    private static CollaborationItem[] ReadScopedItems(OrchestratorWorkspace workspace, string goalId,
        ICollaborationItemStore? collaboration)
    {
        var store = CollaborationItemStore.OpenExisting(workspace.OrchestratorDirectory);
        using var connection = store.OpenConnection();
        connection.CreateFunction<string?, string, bool>("attention_goal_matches",
            (id, value) => string.Equals(id, value, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        using var command = connection.CreateCommand();
        // The goal-id index supplies stored case variants. Preserve the writer's order for tied items.
        command.CommandText = """
            SELECT id, goal_id
            FROM collaboration_items
            WHERE rowid IN (
                SELECT rowid FROM collaboration_items
                WHERE goal_id IS NOT NULL AND attention_goal_matches(goal_id, $goal_id))
            ORDER BY raised_at, status, rowid
            """;
        command.Parameters.AddWithValue("$goal_id", goalId);
        var itemIds = new List<string>();
        var storedGoalIds = new HashSet<string>(StringComparer.Ordinal);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                itemIds.Add(reader.GetString(0));
                storedGoalIds.Add(reader.GetString(1));
            }
        }

        var rows = (collaboration ?? store).ListForGoalIdsAsync(storedGoalIds).GetAwaiter().GetResult()
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        return itemIds.Where(rows.ContainsKey).Select(id => rows[id]).ToArray();
    }

    private static void PrintScoped(AgentOrchestratorKernel kernel, Goal goal, OrchestratorWorkspace workspace,
        ICollaborationItemStore? collaboration)
    {
        // Keep the prefixed text layout in step with the writer's attention show view.
        var showNow = DateTimeOffset.UtcNow;
        PostLandingDutiesTextView.Print([goal]);
        var environmentHeld = EnvironmentHoldAttentionView.Print([goal]);
        environmentHeld |= PlannerBriefAmendmentHoldAttentionView.Print(kernel, [goal]);
        environmentHeld |= OwnerQuestionHoldAttentionView.Print([goal], showNow);
        var rows = CliInvocationPhases.Measure("collaboration-goal-items",
            () => ReadScopedItems(workspace, goal.Id.Value, collaboration));
        var clarificationIdentityUniverse = rows.Where(CliCommandHandlers.IsSpecClarification).ToArray();
        var waits = CliCommandHandlers.HumanWaitsForAttention(kernel, goal.Id, includeHistory: false);
        if (waits.Count > 0 || goal.GateTestObligations.Count > 0)
            HumanWaitsTextView.Print(waits, showNow, includeHistory: false, [goal]);

        var author = new Orchestration.ConductorAuthorHoldReader(workspace.OrchestratorDirectory);
        if (author.StorePresent)
        {
            foreach (var wait in waits)
                Console.WriteLine($"  {wait.Id.Value} {author.Read(wait.GoalId.Value, OperatorAnswerTargetKind.HumanInput, wait.Id.Value).Describe()}");
        }

        var items = CollaborationItemLifecycle.BuildAttentionQueue(rows);
        if (items.Count == 0)
        {
            if (waits.Count == 0 && !environmentHeld)
                Console.WriteLine($"No open attention items for goal {goal.Id.Value}.");
            return;
        }

        var printedClarification = false;
        foreach (var item in items)
        {
            if (CliCommandHandlers.IsSpecClarification(item))
            {
                Console.WriteLine($"[{CliCommandHandlers.ClarificationId(item, clarificationIdentityUniverse)}] {item.Subject}");
                if (author.StorePresent)
                    Console.WriteLine($"    {author.Read(goal.Id.Value, OperatorAnswerTargetKind.Clarification, item.Id).Describe()}");
                if (!string.IsNullOrWhiteSpace(item.Body))
                    Console.WriteLine($"    {item.Body}");
                printedClarification = true;
                continue;
            }

            Console.WriteLine($"[{item.Id[..8]}] ({item.Type}) {item.Subject}");
        }

        if (printedClarification)
            Console.WriteLine($"Answer with: attention answer {goal.Id.Value[..8]} <id> <answer> or --text-file <path> (ids are stable; answering one does not renumber the rest); for a ruling that needs a code change add --route developer [--cause <cause>] --evidence <ref>");
    }
}
