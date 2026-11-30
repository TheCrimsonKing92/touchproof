using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class SqliteOperatorIntentStore
{
    public IReadOnlyList<DriverUsageLandingLink> ReadDriverLandingLinks(IReadOnlyCollection<string> goalIds)
    {
        if (goalIds.Count == 0) return [];
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT driver_session_id, goal_id, created_at FROM operator_intents
            WHERE goal_id IN (SELECT value FROM json_each($goals)) AND driver_session_id IS NOT NULL
              AND status = $applied
            """;
        command.Parameters.AddWithValue("$goals", JsonSerializer.Serialize(goalIds));
        command.Parameters.AddWithValue("$applied", OperatorIntentStatus.Applied.ToString());
        using var reader = command.ExecuteReader();
        var links = new Dictionary<(string Session, string Goal), DateTimeOffset>();
        while (reader.Read())
        {
            var key = (reader.GetString(0), reader.GetString(1));
            var at = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
            if (!links.TryGetValue(key, out var first) || at < first) links[key] = at;
        }
        return links.Select(link => new DriverUsageLandingLink(link.Key.Session, link.Key.Goal, link.Value)).ToArray();
    }
}
