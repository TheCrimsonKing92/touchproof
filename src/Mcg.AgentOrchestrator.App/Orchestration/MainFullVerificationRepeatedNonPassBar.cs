using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainFullVerificationRepeatedNonPassBar
{
    private const int CompletedRecordLimit = 50;
    private const string Window = "window=two-newest-whole-suite-completed-records (excluding yielded)";

    internal static CapabilityBar Create(OrchestratorWorkspace workspace) => Create(workspace.RunEventStorePath);

    internal static CapabilityBar Create(string runEventStorePath) =>
        new("main-full-verification-repeat",
            "Two consecutive whole-suite main full verifications do not end with the same non-passing outcome and detail.",
            _ => Evaluate(runEventStorePath));

    private static CapabilityBarResult Evaluate(string path)
    {
        try
        {
            var records = ReadWindow(path);
            var evidence = $"{Window} limit={CompletedRecordLimit} eligible={records.Count}";
            foreach (var record in records)
            {
                var result = record.Result!;
                var detail = result.Detail switch { null => "(null)", "" => "\"\"", _ => result.Detail };
                evidence += FormattableString.Invariant(
                    $" commit={record.Commit} outcome={result.Outcome} detail={detail} completed={record.CompletedAt:O}");
            }

            if (records.Count < 2)
                return CapabilityBarResult.Clear(evidence);

            var newest = records[0].Result!;
            var previous = records[1].Result!;
            var repeated = newest.Outcome is not ("passed" or MainFullVerificationResult.PassedWithUnconfirmed)
                && string.Equals(newest.Outcome, previous.Outcome, StringComparison.Ordinal)
                && string.Equals(newest.Detail, previous.Detail, StringComparison.Ordinal);
            return repeated ? CapabilityBarResult.Breached(evidence) : CapabilityBarResult.Clear(evidence);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException
            or InvalidDataException or JsonException)
        {
            return CapabilityBarResult.Unevaluable($"{Window} {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static List<MainFullVerificationRecord> ReadWindow(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }

        using var connection = SqliteStoreConnectionPolicy.Open(path, readOnly: true,
            SqliteStoreDurability.PreserveDefaults, foreignKeys: false, operationTag: "CapabilityHealth.MainFullVerificationRepeat",
            busyTimeoutMilliseconds: 1_000, defaultTimeoutSeconds: 1);
        using var command = connection.CreateCommand();
        // Bound the query to the newest 50 completions in store order before filtering.
        // The window is the first two whole-suite records that did not yield.
        command.CommandText = """
            SELECT payload_json FROM run_events
            WHERE event_type = 'conductor.main-full-verification' AND operation = 'completed'
            ORDER BY seq DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", CompletedRecordLimit);
        using var reader = command.ExecuteReader();
        var records = new List<MainFullVerificationRecord>(2);
        while (records.Count < 2 && reader.Read())
        {
            var record = reader.IsDBNull(0) ? null : JsonSerializer.Deserialize<MainFullVerificationRecord>(reader.GetString(0));
            if (record?.Result is not { } result)
                throw new InvalidDataException("Completed main full verification has no result.");
            if (result.ShardOrdinal is not null || result.Outcome == MainFullVerificationResult.Yielded)
                continue;
            if (string.IsNullOrWhiteSpace(result.Outcome) || string.IsNullOrWhiteSpace(record.Commit) || record.CompletedAt is null)
                throw new InvalidDataException("Whole-suite completion lacks an outcome, commit or completion time.");

            records.Add(record);
        }

        return records;
    }
}
