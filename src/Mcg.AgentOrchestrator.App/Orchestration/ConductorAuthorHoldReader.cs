using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record AuthorHold(bool? Held, string? Holder = null, DateTimeOffset? ClaimedAt = null,
    DateTimeOffset? ExpiresAt = null, string? Failure = null)
{
    public string State => Held switch { true => "held", false => "not-held", null => "unknown" };

    internal string Describe() => Held switch
    {
        true => $"Author hold: held holder={Holder} claimedAt={ClaimedAt:O} expiresAt={ExpiresAt:O}",
        false => "Author hold: not-held",
        null => $"Author hold: unknown ({Failure})"
    };
}

internal sealed class ConductorAuthorHoldReader
{
    internal static readonly TimeSpan ClaimHoldWindow = TimeSpan.FromMinutes(30);
    private readonly string path;
    private readonly DateTimeOffset now;
    private readonly AuthorHold? storeFailure;

    internal ConductorAuthorHoldReader(string directory, TimeProvider? time = null)
    {
        path = Path.Combine(directory, "author-claims.db");
        now = (time ?? TimeProvider.System).GetUtcNow();
        try
        {
            File.GetAttributes(path);
            StorePresent = true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            StorePresent = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StorePresent = true;
            storeFailure = new(null, Failure: "store-unreadable");
        }
    }

    internal bool StorePresent { get; }

    internal AuthorHold Read(string goalId, OperatorAnswerTargetKind kind, string id)
    {
        if (!StorePresent) return new(false);
        if (storeFailure is not null) return storeFailure;
        try
        {
            using var connection = SqliteStoreConnectionPolicy.Open(
                path, readOnly: true, durability: SqliteStoreDurability.PreserveDefaults,
                foreignKeys: false, operationTag: nameof(ConductorAuthorHoldReader),
                busyTimeoutMilliseconds: 1000, defaultTimeoutSeconds: 1);
            if (StoreSchemaVersions.Verify(connection, StoreSchemaRegistry.AuthorClaims) != StoreSchemaState.Current)
                return new(null, Failure: "schema-unsupported");

            using var command = connection.CreateCommand();
            command.CommandText = "SELECT outcome, claimed_at FROM author_claims WHERE identity = $identity";
            command.Parameters.AddWithValue("$identity", $"{goalId}:{kind}:{id}");
            using var row = command.ExecuteReader();
            if (!row.Read() || row.GetString(0) is not ("in-flight" or "ready" or "retryable"))
                return new(false);
            if (row.IsDBNull(1) || !DateTimeOffset.TryParseExact(row.GetString(1), "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal, out var claimed) || claimed > DateTimeOffset.MaxValue - ClaimHoldWindow)
                return new(null, Failure: "claim-timestamp-invalid");

            var expiry = claimed + ClaimHoldWindow;
            return now < expiry ? new(true, "Author", claimed, expiry) : new(false);
        }
        catch (Exception ex) when (ex is OverflowException or FormatException)
        {
            return new(null, Failure: "schema-unsupported");
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            return new(null, Failure: "store-unreadable");
        }
    }
}
