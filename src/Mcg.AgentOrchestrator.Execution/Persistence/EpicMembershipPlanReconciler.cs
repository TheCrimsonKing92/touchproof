using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

// All commands participate in the membership transaction opened by the caller.
internal static class EpicMembershipPlanReconciler
{
    internal static void ValidateDestination(SqliteConnection connection, string backlogItemId,
        string destinationEpicId, int position, bool isSameEpic)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), COUNT(CASE WHEN backlog_item_id = $backlog THEN 1 END)
            FROM epic_plan_items WHERE epic_id = $epic
            """;
        command.Parameters.AddWithValue("$backlog", backlogItemId);
        command.Parameters.AddWithValue("$epic", destinationEpicId);
        using var reader = command.ExecuteReader();
        reader.Read();
        var count = reader.GetInt32(0);
        try
        {
            EpicPlanStore.ValidateInsertion(position, count);
        }
        catch (ArgumentException error)
        {
            throw new ArgumentException($"Invalid --plan-at. {error.Message}", error);
        }

        if (!isSameEpic && reader.GetInt32(1) != 0)
            throw new InvalidOperationException(
                $"Backlog item '{backlogItemId}' already has a slice in the destination plan. Omit --plan-at to keep that slice.");
    }

    internal static void Reconcile(SqliteConnection connection, string backlogItemId,
        string? previousEpicId, string destinationEpicId, int? planAt, string actor)
    {
        if (previousEpicId is not null)
        {
            using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM epic_plan_items WHERE epic_id = $epic AND backlog_item_id = $backlog";
            delete.Parameters.AddWithValue("$epic", previousEpicId);
            delete.Parameters.AddWithValue("$backlog", backlogItemId);
            if (delete.ExecuteNonQuery() > 0)
                Renumber(connection, previousEpicId);
        }

        if (planAt is int position)
        {
            Renumber(connection, destinationEpicId, position);
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO epic_plan_items (epic_id, position, kind, backlog_item_id, created_at, created_by)
                VALUES ($epic, $position, 'slice', $backlog, $now, $actor)
                """;
            insert.Parameters.AddWithValue("$epic", destinationEpicId);
            insert.Parameters.AddWithValue("$position", position);
            insert.Parameters.AddWithValue("$backlog", backlogItemId);
            insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$actor", actor);
            insert.ExecuteNonQuery();
        }
    }

    private static void Renumber(SqliteConnection connection, string epicId, int? gapAt = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH ordered AS (
                SELECT id, ROW_NUMBER() OVER (ORDER BY position, id) AS ordinal
                FROM epic_plan_items WHERE epic_id = $epic
            ),
            positions AS (
                SELECT id, ordinal + CASE WHEN ordinal >= $gap THEN 1 ELSE 0 END AS position
                FROM ordered
            )
            UPDATE epic_plan_items AS item
            SET position = positions.position
            FROM positions
            WHERE item.id = positions.id AND item.position <> positions.position
            """;
        command.Parameters.AddWithValue("$epic", epicId);
        command.Parameters.AddWithValue("$gap", (object?)gapAt ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
}
