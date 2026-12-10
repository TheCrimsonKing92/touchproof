using System.Globalization;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class SqliteOrchestratorStateRepository
{
    [StoreSchemaSource("orchestrator-state", "src/Mcg.AgentOrchestrator.Execution/Persistence/SqliteOrchestratorStateRepository.ProviderConnections.cs")]
    internal static void ApplyProviderConnectionsSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS provider_connection_observations (
                profile_id TEXT NOT NULL,
                execution_context INTEGER NOT NULL,
                evidence_source INTEGER NOT NULL,
                result INTEGER NOT NULL,
                authentication_mode INTEGER NOT NULL,
                observed_at TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_provider_connection_observations_identity
                ON provider_connection_observations (profile_id, execution_context);
            """;
        command.ExecuteNonQuery();
    }

    public async Task SaveProviderConnectionObservationAsync(string profileId, ProviderConnectionObservation observation,
        CancellationToken cancellationToken = default)
    {
        ValidateConnectionObservation(profileId, observation);
        cancellationToken.ThrowIfCancellationRequested();
        if (StateDbWriteSession.TryExecute(_dbPath, connection => WriteProviderConnectionObservation(profileId, observation, connection)))
            return;

        var write = await BeginWriteAsync(nameof(SaveProviderConnectionObservationAsync), cancellationToken);
        await using var connection = write.Connection;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteProviderConnectionObservation(profileId, observation, connection);
            await RunNonQueryAsync(connection, "COMMIT", cancellationToken);
            write.Telemetry.Emit("commit");
        }
        catch (Exception exception)
        {
            try { await RunNonQueryAsync(connection, "ROLLBACK", CancellationToken.None); } catch { }
            write.Telemetry.Emit("rollback", exception);
            throw;
        }
    }

    private static void WriteProviderConnectionObservation(string profileId, ProviderConnectionObservation observation,
        SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        // The latest observation controls freshness. Retained unavailability keeps its original state and time.
        command.CommandText = """
            INSERT INTO provider_connection_observations
                (profile_id, execution_context, evidence_source, result, authentication_mode, observed_at)
            VALUES ($profile, $context, $source, $result, $mode, $at)
            ON CONFLICT(profile_id, execution_context) DO UPDATE SET
                prior_unavailable_result = CASE
                    WHEN $decisive OR evidence_source <> excluded.evidence_source OR result = $signedIn THEN NULL
                    WHEN result IN ($toolMissing, $signedOut, $expired) THEN result
                    ELSE prior_unavailable_result END,
                prior_unavailable_at = CASE
                    WHEN $decisive OR evidence_source <> excluded.evidence_source OR result = $signedIn THEN NULL
                    WHEN result IN ($toolMissing, $signedOut, $expired) THEN observed_at
                    ELSE prior_unavailable_at END,
                evidence_source = excluded.evidence_source, result = excluded.result,
                authentication_mode = excluded.authentication_mode, observed_at = excluded.observed_at
            WHERE excluded.observed_at >= provider_connection_observations.observed_at
            """;
        command.Parameters.AddWithValue("$profile", NormalizeConnectionProfileId(profileId));
        command.Parameters.AddWithValue("$context", (int)observation.ExecutionContext);
        command.Parameters.AddWithValue("$source", (int)observation.EvidenceSource);
        command.Parameters.AddWithValue("$result", (int)observation.Result);
        command.Parameters.AddWithValue("$decisive", observation.Result == ProviderConnectionResult.SignedIn ||
            ProviderConnectionStatusAdapters.IsUnavailable(observation.Result));
        command.Parameters.AddWithValue("$signedIn", (int)ProviderConnectionResult.SignedIn);
        command.Parameters.AddWithValue("$toolMissing", (int)ProviderConnectionResult.ToolMissing);
        command.Parameters.AddWithValue("$signedOut", (int)ProviderConnectionResult.SignedOut);
        command.Parameters.AddWithValue("$expired", (int)ProviderConnectionResult.Expired);
        command.Parameters.AddWithValue("$mode", (int)observation.AuthenticationMode);
        command.Parameters.AddWithValue("$at", observation.ObservedAt!.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static string NormalizeConnectionProfileId(string profileId)
    {
        var uppercase = profileId.ToUpperInvariant();
        if (StringComparer.OrdinalIgnoreCase.Equals(profileId, uppercase)) return uppercase;

        // Invariant uppercase can cross an ordinal case boundary, for example from long s to ASCII S.
        var key = new StringBuilder(profileId.Length);
        foreach (var character in profileId.EnumerateRunes())
        {
            var original = character.ToString();
            var candidate = original.ToUpperInvariant();
            key.Append(StringComparer.OrdinalIgnoreCase.Equals(original, candidate) ? candidate : original);
        }
        return key.ToString();
    }

    private static void ValidateConnectionObservation(string profileId, ProviderConnectionObservation observation)
    {
        if (string.IsNullOrWhiteSpace(profileId) || observation.ObservedAt is null || observation.IsHistorical ||
            !Enum.IsDefined(observation.Result) || !Enum.IsDefined(observation.AuthenticationMode))
            throw new InvalidDataException("Invalid provider connection metadata.");
        var hostSource = observation.EvidenceSource is ProviderConnectionSource.CodexLoginStatus or ProviderConnectionSource.ClaudeAuthStatus ||
            observation.EvidenceSource == ProviderConnectionSource.None &&
            observation.Result is ProviderConnectionResult.Unknown or ProviderConnectionResult.Unsupported;
        var host = observation.ExecutionContext == ProviderConnectionContext.Host && hostSource &&
            (observation.Result is ProviderConnectionResult.Unknown or ProviderConnectionResult.SignedIn or ProviderConnectionResult.SignedOut or
                ProviderConnectionResult.Expired or ProviderConnectionResult.ToolMissing or ProviderConnectionResult.TimedOut or
                ProviderConnectionResult.Unsupported or ProviderConnectionResult.OutputLimited ||
            observation is { EvidenceSource: ProviderConnectionSource.CodexLoginStatus,
                Result: ProviderConnectionResult.MaterialPresent, AuthenticationMode: ProviderConnectionAuthMode.ApiKey });
        var material = observation.ExecutionContext == ProviderConnectionContext.WorkerCredentialMaterial &&
            observation.EvidenceSource == ProviderConnectionSource.ClaudePreflight &&
            observation.Result is ProviderConnectionResult.MaterialPresent or ProviderConnectionResult.MaterialUnavailable;
        if (!host && !material) throw new InvalidDataException("Invalid provider connection evidence context.");
    }

    public async Task<ProviderConnectionObservation?> ReadHostProviderConnectionObservationAsync(
        string profileId, ProviderConnectionSource source, CancellationToken cancellationToken = default) =>
        (await ReadHostProviderDispatchEvidenceAsync(profileId, source, cancellationToken)).Latest;

    Task<(ProviderConnectionObservation? Latest, ProviderConnectionObservation? Unavailable)>
        IProviderConnectionEvidenceStore.ReadHostProviderDispatchEvidenceAsync(
            string profileId, ProviderConnectionSource source, CancellationToken cancellationToken) =>
        ReadHostProviderDispatchEvidenceAsync(profileId, source, cancellationToken);

    private async Task<(ProviderConnectionObservation? Latest, ProviderConnectionObservation? Unavailable)>
        ReadHostProviderDispatchEvidenceAsync(
            string profileId, ProviderConnectionSource source, CancellationToken cancellationToken)
    {
        (ProviderConnectionObservation? Latest, ProviderConnectionObservation? Unavailable) evidence = default;
        if (StateDbWriteSession.TryExecute(_dbPath, connection =>
                evidence = ReadHostProviderDispatchEvidence(connection, profileId, source, cancellationToken)))
            return evidence;

        await using var connection = OpenConnection();
        return ReadHostProviderDispatchEvidence(connection, profileId, source, cancellationToken);
    }

    private static (ProviderConnectionObservation? Latest, ProviderConnectionObservation? Unavailable)
        ReadHostProviderDispatchEvidence(
            SqliteConnection connection, string profileId, ProviderConnectionSource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT result, authentication_mode, observed_at, prior_unavailable_result, prior_unavailable_at
            FROM provider_connection_observations
            WHERE profile_id = $profile AND execution_context = $context AND evidence_source = $source
            """;
        command.Parameters.AddWithValue("$profile", NormalizeConnectionProfileId(profileId));
        command.Parameters.AddWithValue("$context", (int)ProviderConnectionContext.Host);
        command.Parameters.AddWithValue("$source", (int)source);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return default;
        var observation = new ProviderConnectionObservation(ProviderConnectionContext.Host, source,
            (ProviderConnectionResult)reader.GetInt32(0), (ProviderConnectionAuthMode)reader.GetInt32(1),
            DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture));
        ValidateConnectionObservation(profileId, observation);
        if (ProviderConnectionStatusAdapters.IsUnavailable(observation.Result)) return (observation, observation);
        if (observation.Result == ProviderConnectionResult.SignedIn || reader.IsDBNull(3)) return (observation, null);
        var priorUnavailable = new ProviderConnectionObservation(ProviderConnectionContext.Host, source,
            (ProviderConnectionResult)reader.GetInt32(3),
            ObservedAt: DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture));
        return (observation, priorUnavailable);
    }

    public async Task<IReadOnlyList<ProviderConnectionObservation>> ReadProviderConnectionEvidenceAsync(string profileId,
        CancellationToken cancellationToken = default)
        => (await ReadProviderConnectionEvidenceAsync(new[] { profileId }, cancellationToken))[profileId];

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<ProviderConnectionObservation>>> ReadProviderConnectionEvidenceAsync(
        IReadOnlyList<string> profileIds, CancellationToken cancellationToken = default)
    {
        var result = profileIds.ToDictionary(id => id, _ => new List<ProviderConnectionObservation>(), StringComparer.OrdinalIgnoreCase);
        if (profileIds.Count == 0) return new Dictionary<string, IReadOnlyList<ProviderConnectionObservation>>();
        await using var connection = OpenConnection();
        // Keep task marker documents and their table rows in the same read snapshot.
        await RunNonQueryAsync(connection, "BEGIN", cancellationToken);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='provider_connection_observations')";
            if ((long)(await command.ExecuteScalarAsync(cancellationToken))! != 0)
            {
                command.CommandText = """
                    SELECT execution_context, evidence_source, result, authentication_mode, observed_at, profile_id
                    FROM provider_connection_observations
                    WHERE profile_id IN (SELECT value FROM json_each($profiles))
                    ORDER BY execution_context
                    """;
                command.Parameters.AddWithValue("$profiles", JsonSerializer.Serialize(profileIds.Select(NormalizeConnectionProfileId)));
                using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var observation = new ProviderConnectionObservation((ProviderConnectionContext)reader.GetInt32(0),
                        (ProviderConnectionSource)reader.GetInt32(1), (ProviderConnectionResult)reader.GetInt32(2),
                        (ProviderConnectionAuthMode)reader.GetInt32(3), DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture));
                    var profileId = reader.GetString(5);
                    ValidateConnectionObservation(profileId, observation);
                    result[profileId].Add(observation);
                }
            }
        }
        var historical = await ProviderConnectionHistoryReader.ReadAsync(connection, profileIds, SerializerOptions, cancellationToken, _readObserver);
        foreach (var pair in historical) result[pair.Key].AddRange(pair.Value);
        await RunNonQueryAsync(connection, "COMMIT", cancellationToken);
        return result.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<ProviderConnectionObservation>)pair.Value,
            StringComparer.OrdinalIgnoreCase);
    }
}
