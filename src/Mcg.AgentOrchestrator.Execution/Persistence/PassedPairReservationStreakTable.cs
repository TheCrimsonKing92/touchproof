using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed record PassedPairReservationStreak(int Count, string? Filter, bool Reported);

public sealed class PassedPairReservationStreakTable
{
    private readonly Func<SqliteConnection> _open;
    private readonly TimeProvider _clock;

    internal PassedPairReservationStreakTable(Func<SqliteConnection> open, TimeProvider clock)
    {
        _open = open;
        _clock = clock;
    }

    [StoreSchemaSource("merge-train-acceptance", "src/Mcg.AgentOrchestrator.Execution/Persistence/PassedPairReservationStreakTable.cs")]
    internal static void EnsureSchema(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS merge_train_passed_pair_reservation_streaks (
                goal_id TEXT PRIMARY KEY,
                unseated_count INTEGER NOT NULL CHECK (unseated_count >= 0),
                last_filter TEXT,
                reported INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    internal static PassedPairReservationStreak Read(SqliteConnection connection, GoalId goal)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT unseated_count, last_filter, reported
            FROM merge_train_passed_pair_reservation_streaks WHERE goal_id = $goal
            """;
        command.Parameters.AddWithValue("$goal", goal.Value);
        using var row = command.ExecuteReader();
        return row.Read()
            ? new(row.GetInt32(0), row.IsDBNull(1) ? null : row.GetString(1), row.GetBoolean(2))
            : new(0, null, false);
    }

    public void Increment(GoalId goal, string filter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filter);
        Execute(goal, """
            INSERT INTO merge_train_passed_pair_reservation_streaks(goal_id, unseated_count, last_filter, updated_at)
            VALUES ($goal, 1, $filter, $now)
            ON CONFLICT(goal_id) DO UPDATE SET unseated_count = unseated_count + 1,
                last_filter = excluded.last_filter, updated_at = excluded.updated_at
            """, filter);
    }

    public void Reset(GoalId goal) => Execute(goal, """
        UPDATE merge_train_passed_pair_reservation_streaks
        SET unseated_count = 0, last_filter = NULL, reported = 0, updated_at = $now
        WHERE goal_id = $goal AND unseated_count > 0
        """);

    public void MarkReported(GoalId goal) => Execute(goal, """
        UPDATE merge_train_passed_pair_reservation_streaks SET reported = 1, updated_at = $now
        WHERE goal_id = $goal AND reported = 0 AND unseated_count > 0
        """);

    private void Execute(GoalId goal, string sql, string? filter = null)
    {
        using var connection = _open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$goal", goal.Value);
        command.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToString("O"));
        if (filter is not null)
            command.Parameters.AddWithValue("$filter", filter);
        command.ExecuteNonQuery();
    }
}
