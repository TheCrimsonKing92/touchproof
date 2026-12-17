using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliAttentionShowJsonQueryCommand
{
    internal static bool IsAttentionShowJsonCommand(IReadOnlyList<string> args) =>
        args.Count is 3 or 4 or 5 &&
        args[0].Equals("attention", StringComparison.OrdinalIgnoreCase) &&
        args[1].Equals("show", StringComparison.OrdinalIgnoreCase) && args[^1] == "--json" &&
        (args.Count == 3 ||
         args.Count == 4 && !args[2].StartsWith("--", StringComparison.Ordinal) ||
         args.Count == 5 && args[2].Equals("--goal", StringComparison.OrdinalIgnoreCase) &&
         !args[3].StartsWith("--", StringComparison.Ordinal)) &&
        !CliCommandHelp.IsCommandSpecificHelp(args);

    internal static void Execute(IReadOnlyList<string> args, IOrchestratorStateQueries stateQueries,
        OrchestratorWorkspace workspace, TimeProvider? time = null, ICollaborationItemStore? collaboration = null)
    {
        var metadata = CliInvocationPhases.Measure("goal-metadata",
            () => stateQueries.ListGoalMetadataAsync().GetAwaiter().GetResult());
        var prefix = args.Count == 3 ? null : args[^2];
        var matches = prefix is null ? metadata : metadata
            .Where(goal => goal.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (prefix is not null)
        {
            if (matches.Count == 0)
                throw new KeyNotFoundException($"No goal found matching prefix '{prefix}'.");
            if (matches.Count > 1)
                throw new InvalidOperationException($"Goal prefix '{prefix}' is ambiguous ({matches.Count} matches).");
        }
        var itemsDb = Path.Combine(workspace.OrchestratorDirectory, "collaboration-items.db");
        var store = new Lazy<ICollaborationItemStore?>(() => collaboration ?? (File.Exists(itemsDb)
            ? CollaborationItemStore.OpenExisting(workspace.OrchestratorDirectory) : null));
        IReadOnlyList<CollaborationItem>? queue = null;
        IReadOnlyList<CollaborationItem> ReadQueue() => queue ??= store.Value is { } queueStore
            ? CliInvocationPhases.Measure("attention-queue", () => queueStore.GetAttentionQueueAsync().GetAwaiter().GetResult())
            : [];

        var kernel = prefix is null
            ? TryLoadGlobalGoals(stateQueries, metadata, ReadQueue)
                ?? LoadGlobalGoals(stateQueries, metadata.Select(goal => new GoalId(goal.Id)).ToArray())
            : CliInvocationPhases.Measure("goal-load", () =>
            {
                var ids = matches.Select(goal => new GoalId(goal.Id)).ToArray();
                if (matches[0].Status.Equals(nameof(GoalStatus.Parked), StringComparison.OrdinalIgnoreCase))
                    return stateQueries.LoadGoalsAsync(ids).GetAwaiter().GetResult();

                var loaded = stateQueries.LoadAttentionShowGoalsAsync(ids).GetAwaiter().GetResult();
                // The goal can be parked between reading metadata and loading its snapshot.
                return loaded.Goals.Any(goal => goal.Status == GoalStatus.Parked)
                    ? stateQueries.LoadGoalsAsync(ids).GetAwaiter().GetResult()
                    : loaded;
            });
        var goal = prefix is null ? null : CliCommandHandlers.ResolveAttentionGoal(kernel, prefix);
        IReadOnlyList<CollaborationItem> items = [];
        IReadOnlyList<CollaborationItem> identityUniverse = [];
        IReadOnlyList<string>? clarificationIdentityKeys = null;
        if (store.Value is { } itemStore)
        {
            if (goal is null)
            {
                items = ReadQueue();
                clarificationIdentityKeys = CliInvocationPhases.Measure("collaboration-items",
                    () => itemStore.ListCorrelationStatusesAsync(SpecClarificationKey.Prefix).GetAwaiter().GetResult()
                        .Select(row => row.CorrelationKey).ToArray());
            }
            else
            {
                using var phase = CliInvocationPhases.Start("collaboration-goal-items");
                var rows = itemStore.ListAsync(goal.Id.Value).GetAwaiter().GetResult();
                items = CollaborationItemLifecycle.BuildAttentionQueue(rows);
                // Resolved clarifications still participate in stable clarification identities.
                identityUniverse = rows.Where(CliCommandHandlers.IsSpecClarification).ToArray();
            }
        }
        var decisions = prefix is null
            ? OwnerDecisionReader.ReadAsync(OwnerQuestionReadModelFactory.ForWorkspace(workspace)).GetAwaiter().GetResult()
            : null;
        using var renderPhase = CliInvocationPhases.Start("render");
        var waits = CliCommandHandlers.HumanWaitsForAttention(kernel, goal?.Id, includeHistory: false);
        items = CliCommandHandlers.CollaborationItemsForAttention(items, kernel, goal?.Id, includeHistory: false);
        Console.WriteLine(AttentionShowAgentReadView.Render(goal?.Id.Value, waits, items,
            item => CliCommandHandlers.IsSpecClarification(item)
                ? clarificationIdentityKeys is null
                    ? CliCommandHandlers.ClarificationId(item, identityUniverse)
                    : AttentionClarificationIdentity.DisplayId(item.CorrelationKey!, clarificationIdentityKeys)
                : null, time, kernel.Goals, decisions,
            PlannerBriefAmendmentHoldAttentionView.Holds(kernel, kernel.Goals.Where(candidate => goal is null || candidate.Id == goal.Id))));
    }

    private static AgentOrchestratorKernel? TryLoadGlobalGoals(IOrchestratorStateQueries queries,
        IReadOnlyList<GoalSummary> metadata, Func<IReadOnlyList<CollaborationItem>> readQueue)
    {
        if (metadata.Count == 0)
            return new AgentOrchestratorKernel();

        IReadOnlyList<HumanInputRequestSnapshot> openWaits;
        try
        {
            openWaits = CliInvocationPhases.Measure("open-human-waits",
                () => queries.ListOpenHumanInputRequestsAsync().GetAwaiter().GetResult());
        }
        catch (NotSupportedException)
        {
            return RecordGlobalGoalLoadDecline("open-waits-unsupported");
        }

        try
        {
            // Keep the capability check for query implementations that require a full load.
            CliInvocationPhases.Measure("gate-obligation-goal-ids",
                () => queries.ListGateTestObligationGoalIdsAsync().GetAwaiter().GetResult());
        }
        catch (NotSupportedException)
        {
            return RecordGlobalGoalLoadDecline("gate-obligation-query-unsupported");
        }

        AttentionReadProjection? projection;
        try
        {
            projection = CliInvocationPhases.Measure("attention-projection",
                () => queries.ReadAttentionProjectionAsync(new AttentionProjectionReadOptions(IncludeGateEvidence: true),
                    CancellationToken.None).GetAwaiter().GetResult());
        }
        catch (NotSupportedException)
        {
            return RecordGlobalGoalLoadDecline("attention-projection-unsupported");
        }
        if (projection is null)
            return RecordGlobalGoalLoadDecline("attention-projection-unavailable");

        // Parked goals can still contribute retry feedback. Skip them only when the projection rules it out.
        var parkedWithoutRetryFeedback = projection.Goals
            .Where(goal => goal.Status == GoalStatus.Parked && goal.HasRetryFeedbackDelivery == false)
            .Select(goal => goal.GoalId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (metadata.Any(goal => goal.Status.Equals(nameof(GoalStatus.Parked), StringComparison.OrdinalIgnoreCase) &&
                !parkedWithoutRetryFeedback.Contains(goal.Id)))
            return RecordGlobalGoalLoadDecline("parked-goal-retry-feedback");

        var queue = readQueue();
        var dutyIds = CliInvocationPhases.Measure("post-landing-duty-goal-ids",
            () => AttentionReadGoalSelection.ReadPostLandingDutyGoalIds(queries, metadata, projection));
        var selection = AttentionReadGoalSelection.Select(metadata, openWaits, queue, queue, dutyIds);
        if (selection.Decline)
            return RecordGlobalGoalLoadDecline("parked-goal-attention-rows");

        var selectedIds = selection.GoalIds.Select(id => id.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Like the renderer, the projection includes only authoritative-brief obligations, even for archived goals.
        selectedIds.UnionWith(projection.GateEvidence.Select(row => row.GoalId));
        selectedIds.UnionWith(projection.OwnerQuestions.Select(row => row.GoalId));
        // Live goals can contribute retry feedback even when they have no open wait, item, or duty.
        string[] excludedStatuses =
        [
            nameof(GoalStatus.Completed), nameof(GoalStatus.Cancelled), nameof(GoalStatus.Superseded), nameof(GoalStatus.Parked)
        ];
        var ids = metadata.Where(goal => selectedIds.Contains(goal.Id) ||
                !excludedStatuses.Contains(goal.Status, StringComparer.OrdinalIgnoreCase))
            .Select(goal => new GoalId(goal.Id)).ToArray();
        return LoadGlobalGoals(queries, ids);
    }

    private static AgentOrchestratorKernel? RecordGlobalGoalLoadDecline(string reason)
    {
        CliInvocationPhases.Start("global-goal-load-declined:" + reason)?.Dispose();
        return null;
    }

    private static AgentOrchestratorKernel LoadGlobalGoals(IOrchestratorStateQueries queries, GoalId[] ids) =>
        CliInvocationPhases.Measure("goal-load", () => ids.Length == 0
            ? new AgentOrchestratorKernel()
            : queries.LoadGoalsAsync(ids).GetAwaiter().GetResult());
}
