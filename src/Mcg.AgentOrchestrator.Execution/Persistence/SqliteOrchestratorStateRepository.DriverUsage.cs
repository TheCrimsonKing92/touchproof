using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class SqliteOrchestratorStateRepository
{
    internal async Task<IReadOnlySet<string>> FindWorkerProviderSessionsAsync(IEnumerable<string> sessionIds)
    {
        var sought = sessionIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (sought.Count == 0) return sought;

        var found = await WithBusyRetryAsync(async () =>
        {
            using var connection = OpenConnection();
            using var schema = connection.CreateCommand();
            schema.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_schema WHERE name = 'goal_task_history' AND type = 'table')";
            var hasHistory = (long)(await schema.ExecuteScalarAsync())! != 0;
            using var command = connection.CreateCommand();
            var history = hasHistory ? """
                UNION ALL SELECT json_extract(entry_json, '$.ProviderSessionId') FROM goal_task_history WHERE kind = 'dispatch'
                """ : "";
            command.CommandText = $"""
                WITH sessions(id) AS (
                    SELECT json_extract(task.value, '$.LastDispatch.ProviderSessionId')
                    FROM goals, json_each(goals.snapshot_json, '$.Tasks') task
                    UNION ALL SELECT json_extract(entry.value, '$.ProviderSessionId')
                    FROM goals, json_each(goals.snapshot_json, '$.Tasks') task, json_each(task.value, '$.DispatchHistory') entry
                    {history}
                )
                SELECT DISTINCT id FROM sessions WHERE id COLLATE NOCASE IN (SELECT value FROM json_each($ids))
                """;
            command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(sought));
            using var reader = await command.ExecuteReaderAsync();
            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync()) matches.Add(reader.GetString(0));
            return matches;
        }, CancellationToken.None);

        sought.ExceptWith(found);
        if (sought.Count > 0)
        {
            var archived = await ReadArchivedDispatchUsageAsync((_, _) => true, providerSessionIds: sought);
            found.UnionWith(archived.Select(record => record.Dispatch.ProviderSessionId!));
        }
        return found;
    }
}
