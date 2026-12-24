using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// Read-only access: opening the owner console must never create or migrate a conductor store.
internal sealed class OwnerActivityEvidenceReader(string databasePath, Action? contentRead = null)
{
    private readonly OwnerActivityEvidenceCache _cache = new();

    internal OwnerActivityTestEvidence? Read(OwnerConductEvent item)
    {
        var id = OwnerEventFields.Field(item, "receipt");
        if (id is null) return null;
        return _cache.Observe(item, _ => ObserveReceipt(id));
    }

    private OwnerJointGateEvidenceStore.Observation? ObserveReceipt(string id)
    {
        var sources = new OwnerJointGateEvidenceStore.SourceSnapshot();
        try
        {
            var database = Path.GetFullPath(databasePath);
            var directory = Path.GetDirectoryName(database)!;
            sources.Track(database, directory);
            sources.Track(database + "-wal", directory);
            if (!File.Exists(database)) return new(null, sources);
            contentRead?.Invoke();
            using var connection = SqliteStoreConnectionPolicy.Open(
                database, readOnly: true, SqliteStoreDurability.PreserveDefaults, foreignKeys: false,
                operationTag: "OwnerActivityEvidenceReader.Read", busyTimeoutMilliseconds: 0, defaultTimeoutSeconds: 1);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT failed_checks_json, gate_test_result_paths_json, attributed_members_json
                FROM cohort_receipts WHERE receipt_id=$id;
                """;
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return new(null, sources);
            var checks = JsonSerializer.Deserialize<string[]>(reader.GetString(0)) ?? [];
            var paths = JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [];
            var own = JsonSerializer.Deserialize<AcceptanceCohortAttributedMember[]>(reader.GetString(2)) ?? [];
            var tests = own.SelectMany(member => member.ReproducedFailingTests).Distinct().ToArray();
            var failures = paths.SelectMany(path =>
            {
                var fullPath = sources.Track(path, directory);
                contentRead?.Invoke();
                var result = AcceptanceTrxFailureReader.Read(fullPath);
                if (result.Status == AcceptanceTrxReadStatus.Unreadable) sources.Invalidate();
                return result.Failures;
            }).ToArray();
            if (tests.Length == 0) tests = failures.Select(failure => failure.TestName).OfType<string>().Distinct().ToArray();
            return new(new(tests, checks, own.Length > 0,
                failures.Length == 0 ? null : OwnerGateFailureEvidence.Describe(failures[0])), sources);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return null; }
    }
}
