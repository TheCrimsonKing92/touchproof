using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class ProviderHoldFactStore
{
    internal const int FormatVersion = 2;

    internal sealed record Result(Dictionary<string, ProviderHoldFacts> Facts,
        HashSet<string> Missing, HashSet<string> Stale);

    [StoreSchemaSource("orchestrator-state", "src/Mcg.AgentOrchestrator.Execution/Persistence/ProviderHoldFactStore.cs")]
    internal static async Task CreateSchemaAsync(SqliteConnection connection, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.CommandTimeout = 1;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS provider_hold_facts (
                goal_id TEXT PRIMARY KEY,
                marker TEXT NOT NULL,
                format_version INTEGER NOT NULL,
                facts_json TEXT NOT NULL
            )
            """;
        await command.ExecuteNonQueryAsync(token);
    }

    internal static ProviderHoldFacts? TryExtract(ProviderUsageGoalEvidence evidence)
    {
        try { return ProviderHoldFactExtractor.Extract(evidence); }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            // An unusable optional projection must not break startup or preserve an older answer.
            return null;
        }
    }

    internal static async Task ReplaceAsync(SqliteCommand command, string id, string marker,
        ProviderHoldFacts? facts, CancellationToken token)
    {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", id);
        if (facts is null)
            command.CommandText = "DELETE FROM provider_hold_facts WHERE goal_id = $id";
        else
        {
            command.CommandText = """
                INSERT INTO provider_hold_facts(goal_id, marker, format_version, facts_json)
                VALUES ($id, $marker, $version, $json)
                ON CONFLICT(goal_id) DO UPDATE SET marker = excluded.marker,
                    format_version = excluded.format_version, facts_json = excluded.facts_json
                """;
            command.Parameters.AddWithValue("$marker", marker);
            command.Parameters.AddWithValue("$version", FormatVersion);
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(facts));
        }
        await command.ExecuteNonQueryAsync(token);
    }

    private static ProviderHoldFacts? Decode(string id, object value)
    {
        if (value is not string json) return null;
        try
        {
            var row = JsonSerializer.Deserialize<ProviderHoldFacts>(json);
            // Version 2 uses a fixed canonical encoding. Reject omitted fields even when
            // the serializer could silently supply their default value.
            if (row?.GoalId == id && !row.Exhaustions.IsDefault && !row.SeedAttempts.IsDefault &&
                !row.RecoveryAttempts.IsDefault && row.Schedule is not null && row.Schedule.IsComplete() &&
                row.Exhaustions.All(item => item is { TaskId: not null, Provider: not null, WorkerName: not null,
                    Kind: ProviderFailureKind.BudgetExhausted or ProviderFailureKind.AuthenticationRequired,
                    OutcomeRule: not null }) &&
                row.SeedAttempts.Concat(row.RecoveryAttempts).All(item => item?.GoalId == id && item.ProviderName != null) &&
                JsonSerializer.Serialize(row) == json)
                return row;
        }
        catch (JsonException) { }
        return null;
    }

    private static async Task<string?> MarkerAsync(SqliteConnection connection, string id, CancellationToken token)
    {
        var archive = await ProviderHoldSeedEvidenceStore.HasArchiveAsync(connection, token);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {ProviderHoldSeedEvidenceStore.MarkerSql(archive)} FROM goals g
            {(archive ? "LEFT JOIN goal_snapshot_archive a ON a.goal_id = g.id" : "")}
            WHERE g.id = $id
            """;
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteScalarAsync(token) as string;
    }

    internal static async Task<Result> ReadAsync(SqliteConnection connection, IReadOnlyCollection<GoalId> ids,
        CancellationToken token)
    {
        var result = new Result(new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        using var command = connection.CreateCommand();
        using var snapshot = command.Transaction is null ? connection.BeginTransaction(deferred: true) : null;
        command.Transaction ??= snapshot;
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='provider_hold_facts'";
        var exists = await command.ExecuteScalarAsync(token) is not null;
        var valid = ProviderHoldIndexStamp.TryRead(connection, token) is { IsValid: true };
        command.CommandText = "SELECT marker, format_version, facts_json FROM provider_hold_facts WHERE goal_id=$id";
        var parameter = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in ids.Distinct())
        {
            if (!exists || await MarkerAsync(connection, id.Value, token) is not { } marker)
            {
                result.Missing.Add(id.Value);
                continue;
            }
            parameter.Value = id.Value;
            using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                result.Missing.Add(id.Value);
            else if (valid && reader.GetValue(0) is string source && source == marker &&
                reader.GetValue(1) is long version && version == FormatVersion &&
                Decode(id.Value, reader.GetValue(2)) is { } facts)
                result.Facts.Add(id.Value, facts);
            else
                result.Stale.Add(id.Value);
        }
        return result;
    }

    internal static async Task<Result> ResolveAsync(SqliteConnection connection, IReadOnlyCollection<GoalId> ids,
        JsonSerializerOptions options, CancellationToken token, Action<GoalSnapshotReadObservation>? observer = null)
    {
        var result = await ReadAsync(connection, ids, token);
        foreach (var id in result.Missing.Concat(result.Stale))
        {
            if (await CanonicalAsync(connection, id, options, token, observer) is { } row)
                result.Facts.Add(id, row.Facts);
        }
        return result;
    }

    private sealed record Pending(string Marker, ProviderHoldFacts Facts);

    private static async Task<Pending?> CanonicalAsync(SqliteConnection connection, string id,
        JsonSerializerOptions options, CancellationToken token, Action<GoalSnapshotReadObservation>? observer)
    {
        Pending? row = null;
        try
        {
            await ProviderHoldSeedEvidenceReader.ReadSnapshotsAsync(connection, [new(id)], options, token, observer,
                (evidence, marker) =>
                {
                    if (TryExtract(evidence) is { } facts) row = new(marker, facts);
                });
        }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            return null;
        }
        return row;
    }

    private static async Task<Pending?> ProjectAsync(SqliteConnection connection, string id,
        JsonSerializerOptions options, CancellationToken token, Action<GoalSnapshotReadObservation>? observer)
    {
        using var command = connection.CreateCommand();
        using var snapshot = connection.BeginTransaction(deferred: true);
        command.Transaction = snapshot;
        var marker = await MarkerAsync(connection, id, token);
        if (marker is null) return null;
        command.CommandText = """
            SELECT evidence_json FROM provider_hold_seed_evidence
            WHERE goal_id=$id AND marker=$marker AND format_version=$version
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$marker", marker);
        command.Parameters.AddWithValue("$version", ProviderHoldSeedEvidenceStore.FormatVersion);
        if (ProviderHoldIndexStamp.TryRead(connection, token) is { IsValid: true } &&
            ExtractStored(id, await command.ExecuteScalarAsync(token), options) is { } facts)
            return new(marker, facts);

        return await CanonicalAsync(connection, id, options, token, observer);
    }

    private static ProviderHoldFacts? ExtractStored(string id, object? payload, JsonSerializerOptions options)
    {
        if (payload is not byte[] bytes ||
            ProviderHoldSeedEvidenceStore.TryDecode(id, bytes, options) is not { } evidence)
            return null;

        // A typed refusal alone cannot establish whether a worker result took precedence.
        // Leave all interpretation of the diagnostic to ProviderHoldEvidence.Read.
        foreach (var task in evidence.Tasks)
        {
            foreach (var receipt in task.VerificationHistory)
            {
                if (receipt.ExitCode != 0 && string.IsNullOrWhiteSpace(receipt.StandardError) &&
                    string.IsNullOrWhiteSpace(receipt.StandardOutput))
                    return null;
            }
        }
        return TryExtract(evidence);
    }

    internal static async Task<IReadOnlySet<string>> BackfillAsync(SqliteConnection connection,
        JsonSerializerOptions options, CancellationToken token, int batchSize = 100,
        Action<GoalSnapshotReadObservation>? observer = null, Action<string, bool>? materializing = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        await ProviderHoldSeedEvidenceStore.CreateSchemaAsync(connection, token);
        await CreateSchemaAsync(connection, token);
        var missing = new HashSet<string>(StringComparer.Ordinal);
        using var scan = connection.CreateCommand();
        scan.CommandText = "SELECT id FROM goals WHERE id > $after ORDER BY id LIMIT 1";
        var after = scan.Parameters.AddWithValue("$after", "");
        var batch = new List<Pending>();
        while (true)
        {
            var id = await scan.ExecuteScalarAsync(token) as string;
            if (id is not null)
            {
                after.Value = id;
                if ((await ReadAsync(connection, [new(id)], token)).Facts.Count != 0) continue;

                materializing?.Invoke(id, true);
                try
                {
                    if (await ProjectAsync(connection, id, options, token, observer) is { } row)
                        batch.Add(row);
                    else
                        missing.Add(id);
                }
                finally { materializing?.Invoke(id, false); }
                if (batch.Count < batchSize) continue;
            }
            if (batch.Count > 0)
            {
                await PublishAsync(connection, batch, missing, token);
                batch.Clear();
            }
            if (id is null) return missing;
        }
    }

    private static async Task PublishAsync(SqliteConnection connection, List<Pending> batch,
        HashSet<string> missing, CancellationToken token)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var changed = false;
        foreach (var row in batch)
        {
            var id = row.Facts.GoalId;
            if (await MarkerAsync(connection, id, token) != row.Marker)
            {
                missing.Add(id);
                continue;
            }
            if ((await ReadAsync(connection, [new(id)], token)).Facts.Count != 0) continue;
            await ReplaceAsync(command, id, row.Marker, row.Facts, token);
            changed = true;
        }
        if (changed) await ProviderHoldIndexStamp.AdvanceAsync(connection, token);
        transaction.Commit();
    }
}
