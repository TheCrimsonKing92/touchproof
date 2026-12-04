using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class SqliteOrchestratorStateRepository
{
    public async Task<IReadOnlyList<OwnerQuestionGoalFact>?> ListOwnerQuestionGoalFactsAsync(
        IReadOnlyCollection<GoalId> goalIds, CancellationToken cancellationToken = default)
    {
        if (goalIds.Count == 0) return [];

        await using var connection = OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id,
                COALESCE(json_extract(snapshot_json, '$.CurrentHold.State') COLLATE NOCASE = 'steward-owner-question', 0),
                EXISTS (
                    SELECT 1 FROM json_each(snapshot_json, '$.Tasks') AS task
                    WHERE json_extract(task.value, '$.Status') COLLATE NOCASE
                        IN ('{WorkTaskStatus.WaitingForHuman}', {(int)WorkTaskStatus.WaitingForHuman})
                ),
                NOT EXISTS (
                    SELECT 1 FROM json_each(snapshot_json, '$.Tasks') AS task
                    WHERE COALESCE(json_extract(task.value, '$.Status') COLLATE NOCASE
                        IN ('{WorkTaskStatus.Completed}', {(int)WorkTaskStatus.Completed}), 0) = 0
                )
            FROM goals
            WHERE id IN (SELECT value FROM json_each($ids)) AND json_valid(snapshot_json)
            """;
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(goalIds.Select(id => id.Value)));
        _statementObserver?.Invoke(command.CommandText);

        var facts = new List<OwnerQuestionGoalFact>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            facts.Add(new(reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3)));
        return facts;
    }
}
