using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SchemaBehindGoalRetentionFactsReader
{
    public static IReadOnlyList<StoredGoalRetentionFact>? Read(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            var facts = new List<StoredGoalRetentionFact>();
            using var connection = StateDbConnectionFactory.Open(path, StateDbConnectionProfile.MigrationProbeRead,
                StateDbConnectionFactory.FastFailBusyTimeoutMilliseconds);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, status, updated_at FROM goals";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(1) ||
                    !Enum.TryParse<GoalStatus>(reader.GetString(1), out var status) || !Enum.IsDefined(status))
                    return null;

                DateTimeOffset? updated = !reader.IsDBNull(2) && DateTimeOffset.TryParse(reader.GetString(2),
                    CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
                facts.Add(new StoredGoalRetentionFact(reader.GetString(0), status, updated));
            }
            return facts;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }
}
