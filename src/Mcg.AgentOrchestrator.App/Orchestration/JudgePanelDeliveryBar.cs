using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class JudgePanelDeliveryBar
{
    private static readonly TimeSpan DeliveryWindow = TimeSpan.FromHours(12);
    private static readonly string[] TimestampFormats =
        ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"];

    internal static CapabilityBar Create(OrchestratorWorkspace workspace)
    {
        var path = Path.Combine(workspace.OrchestratorDirectory, StoreSchemaRegistry.JudgePanel.Database);
        return new("judge-panel",
            "The judge panel delivers a complete judgment within the 12-hour window when cases arrive, and no judge stays suspended past the cooldown cap.",
            now => Evaluate(path, now));
    }

    private static CapabilityBarResult Evaluate(string path, DateTimeOffset now)
    {
        try
        {
            _ = File.GetAttributes(path);
            using var connection = SqliteStoreConnectionPolicy.Open(path, readOnly: true,
                SqliteStoreDurability.PreserveDefaults, foreignKeys: false, operationTag: "CapabilityHealth.JudgePanel",
                busyTimeoutMilliseconds: 1_000, defaultTimeoutSeconds: 1);
            using var snapshot = connection.BeginTransaction(deferred: true);
            var overdue = ReadOverdueJudges(connection, snapshot, now);
            var (arrived, completed, supersededAfterJudgment) = ReadCaseCounts(connection, snapshot, now);
            var suspensions = overdue.Count == 0 ? "no overdue judges" : string.Join(", ", overdue);
            var evidence = FormattableString.Invariant(
                $"suspensionCooldownCap={ConductorJudgePanelBudgets.SuspensionCooldownCap:c} overdueJudges=[{suspensions}] deliveryWindow={DeliveryWindow.TotalHours}h arrivedCases={arrived} completedCases={completed} supersededAfterJudgment={supersededAfterJudgment}");
            return overdue.Count > 0 || (arrived > 0 && completed == 0)
                ? CapabilityBarResult.Breached(evidence)
                : CapabilityBarResult.Clear(evidence);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return CapabilityBarResult.Unevaluable("judge panel store is missing");
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException
            or InvalidDataException or JsonException or InvalidOperationException)
        {
            return CapabilityBarResult.Unevaluable($"judge panel store is unreadable: {exception.Message}");
        }
    }

    private static List<string> ReadOverdueJudges(SqliteConnection connection, SqliteTransaction snapshot,
        DateTimeOffset now)
    {
        var overdue = new List<string>();
        using var command = connection.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText = "SELECT judge, state, suspended_at FROM panel_judge_health ORDER BY judge COLLATE BINARY";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var judge = reader.GetString(0);
            if (string.IsNullOrWhiteSpace(judge))
                throw new InvalidDataException("A judge health row is missing its judge identity.");
            var state = reader.GetString(1);
            if (state == "active")
                continue;
            if (state != "suspended")
                throw new InvalidDataException($"Judge {judge} has an invalid health state.");
            if (ReadTimestamp(reader, 2, $"judge {judge}") is not { } started)
                throw new InvalidDataException($"Suspended judge {judge} has no suspended_at timestamp.");

            var age = now - started;
            if (age > ConductorJudgePanelBudgets.SuspensionCooldownCap)
                overdue.Add(FormattableString.Invariant($"{judge} suspensionAge={age:c}"));
        }

        return overdue;
    }

    private static (long Arrived, long Completed, long SupersededAfterJudgment) ReadCaseCounts(SqliteConnection connection,
        SqliteTransaction snapshot, DateTimeOffset now)
    {
        long arrived = 0;
        var completionCandidates = new List<(string Id, bool IsSuperseded)>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = snapshot;
            command.CommandText = """
                SELECT c.case_id, c.admitted_at, c.completed_at,
                    CASE WHEN c.status = 'terminal' AND c.terminal IN ($completed, $superseded) AND c.completed_at IS NOT NULL
                    THEN EXISTS (SELECT 1 FROM panel_calls j WHERE j.case_id = c.case_id AND j.result_json IS NOT NULL)
                    ELSE 0 END,
                    c.terminal = $superseded
                FROM panel_cases c
                WHERE c.admitted_at IS NOT NULL OR c.completed_at IS NOT NULL
                """;
            command.Parameters.AddWithValue("$completed", PanelV0Contract.Token(PanelCaseTerminal.Completed));
            command.Parameters.AddWithValue("$superseded", PanelV0Contract.Token(PanelCaseTerminal.Superseded));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                if (IsInWindow(ReadTimestamp(reader, 1, id), now))
                    arrived++;
                if (IsInWindow(ReadTimestamp(reader, 2, id), now) && reader.GetBoolean(3))
                    completionCandidates.Add((id, reader.GetBoolean(4)));
            }
        }

        long completed = 0;
        long supersededAfterJudgment = 0;
        foreach (var (id, isSuperseded) in completionCandidates)
        {
            var results = ConductorJudgePanelCaseStore.ReadCompletedCalls(connection, snapshot, id)
                .Select(call => call.Result).ToArray();
            if (results.Any(result => result is null || string.IsNullOrWhiteSpace(result.Judge) || !Enum.IsDefined(result.Outcome)))
                throw new InvalidDataException($"Case {id} has a malformed judge call receipt.");
            if (PanelJudgmentCompleteness.Evaluate(results).Outcome == PanelJudgmentOutcome.Complete)
            {
                completed++;
                if (isSuperseded)
                    supersededAfterJudgment++;
            }
        }

        return (arrived, completed, supersededAfterJudgment);
    }

    private static bool IsInWindow(DateTimeOffset? timestamp, DateTimeOffset now) =>
        timestamp is { } value && value <= now && now - value <= DeliveryWindow;

    private static DateTimeOffset? ReadTimestamp(SqliteDataReader reader, int ordinal, string identity)
    {
        if (reader.IsDBNull(ordinal))
            return null;
        if (DateTimeOffset.TryParseExact(reader.GetString(ordinal), TimestampFormats,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
            return timestamp;
        throw new InvalidDataException($"{identity} has a malformed {reader.GetName(ordinal)} timestamp.");
    }
}
