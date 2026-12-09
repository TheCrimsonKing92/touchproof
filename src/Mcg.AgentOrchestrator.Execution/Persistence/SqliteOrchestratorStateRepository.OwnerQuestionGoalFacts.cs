using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class SqliteOrchestratorStateRepository
{
    public async Task<IReadOnlyList<OwnerQuestionGoalFact>?> ListOwnerQuestionGoalFactsAsync(
        IReadOnlyCollection<GoalId> goalIds, CancellationToken cancellationToken = default)
    {
        if (goalIds.Count == 0) return [];

        await using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id,
                COALESCE(json_extract(snapshot_json, '$.CurrentHold.State') COLLATE NOCASE = 'steward-owner-question', 0),
                CASE
                    WHEN status COLLATE NOCASE <> '{GoalStatus.Failed}'
                        AND EXISTS (
                            SELECT 1 FROM json_each(snapshot_json, '$.Tasks') AS task
                            WHERE json_extract(task.value, '$.Status') COLLATE NOCASE
                                IN ('{WorkTaskStatus.WaitingForHuman}', {(int)WorkTaskStatus.WaitingForHuman})
                        )
                    THEN id NOT IN (
                        SELECT goal_id FROM human_input_requests
                        WHERE COALESCE(json_extract(snapshot_json, '$.IsCompleted'), 0) = 0
                    )
                    ELSE 0
                END,
                NOT EXISTS (
                    SELECT 1 FROM json_each(snapshot_json, '$.Tasks') AS task
                    WHERE COALESCE(json_extract(task.value, '$.Status') COLLATE NOCASE
                        IN ('{WorkTaskStatus.Completed}', {(int)WorkTaskStatus.Completed}), 0) = 0
                ),
                CASE WHEN json_extract(snapshot_json, '$.CurrentHold.State') = 'author-owner-question'
                    THEN json_extract(snapshot_json, '$.CurrentHold.Blocker') END
            FROM goals
            WHERE id IN (SELECT value FROM json_each($ids)) AND json_valid(snapshot_json)
            """;
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(goalIds.Select(id => id.Value)));
        _statementObserver?.Invoke(command.CommandText);

        var facts = new List<OwnerQuestionGoalFact>();
        var unresolvedWaits = new List<int>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var hasStewardQuestion = reader.GetBoolean(1);
                if (!hasStewardQuestion && reader.GetBoolean(2))
                    unresolvedWaits.Add(facts.Count);
                facts.Add(new(reader.GetString(0), hasStewardQuestion, false, reader.GetBoolean(3),
                    AuthorOwnerQuestionBlocker: reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }

        if (unresolvedWaits.Count > 0)
        {
            var ids = unresolvedWaits.Select(index => new GoalId(facts[index].GoalId)).ToArray();
            var repaired = await ReadOwnerQuestionWaitRepairAsync(connection, ids, cancellationToken);
            var goalsWithRequests = repaired.HumanInputRequests.Where(request => !request.IsCompleted)
                .Select(request => request.GoalId).ToHashSet();
            foreach (var index in unresolvedWaits)
            {
                var fact = facts[index];
                var goal = repaired.GetGoal(new GoalId(fact.GoalId));
                facts[index] = fact with
                {
                    HasRepairableHumanWait = goalsWithRequests.Contains(goal.Id),
                    AllTasksCompleted = goal.Tasks.All(task => task.Status == WorkTaskStatus.Completed),
                    StatusAfterWaitRepair = goal.Status
                };
            }
        }

        transaction.Commit();
        return facts;
    }

    private async Task<AgentOrchestratorKernel> ReadOwnerQuestionWaitRepairAsync(
        SqliteConnection connection, IReadOnlyCollection<GoalId> ids, CancellationToken cancellationToken)
    {
        // A task wait alone does not establish a question. Project the inputs for the
        // kernel's repair, including verification and brief evidence that can affect status.
        // The parked-wait sweep can complete a task even when there is no request row.
        // The projection skips archive hydration, engineering practices and unrelated goal fields.
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT json_object(
                'Id', id,
                'Objective', objective,
                'Status', snapshot_json -> '$.Status',
                'Tasks', snapshot_json -> '$.Tasks',
                'Timeline', snapshot_json -> '$.Timeline',
                'TimelineInTable', snapshot_json -> '$.TimelineInTable',
                'CreatedAt', snapshot_json -> '$.CreatedAt',
                'BriefVersions', snapshot_json -> '$.BriefVersions',
                'RefinedSpec', snapshot_json -> '$.RefinedSpec',
                'RefinedSpecVersions', snapshot_json -> '$.RefinedSpecVersions',
                'ClarificationRoundCount', COALESCE(snapshot_json ->> '$.ClarificationRoundCount', 0),
                'ExplicitDisposition', snapshot_json -> '$.ExplicitDisposition',
                'ParkedLifecycleStatus', snapshot_json -> '$.ParkedLifecycleStatus',
                'LatestAcceptanceFailure', snapshot_json -> '$.LatestAcceptanceFailure',
                'AcceptanceFailureDeferredForRetry', snapshot_json -> '$.AcceptanceFailureDeferredForRetry',
                'EffectiveAcceptanceCriteriaCorrections', snapshot_json -> '$.EffectiveAcceptanceCriteriaCorrections',
                'CriterionEvidenceObligations', snapshot_json -> '$.CriterionEvidenceObligations',
                'GateTestObligations', snapshot_json -> '$.GateTestObligations',
                'CurrentHold', snapshot_json -> '$.CurrentHold')
            FROM goals
            WHERE id IN (SELECT value FROM json_each($ids))
            """;
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids.Select(id => id.Value)));
        _statementObserver?.Invoke(command.CommandText);

        var projected = new List<GoalSnapshot>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var markers = new GoalTaskHistoryStore.DocumentMarkers();
                var snapshot = TaskHistoryStore.DecodeDocument(reader.GetString(0), markers);
                var hydrated = await TaskHistoryStore.HydrateDecodedAsync(
                    connection, snapshot, markers, hotDocumentWasStub: false, cancellationToken, readObserver: null);
                projected.Add(hydrated ?? throw new JsonException("Owner question wait projection was null."));
            }
        }

        return await LoadFromConnectionAsync(connection, ids, cancellationToken,
            includePractices: false, preloadedGoals: projected);
    }
}
