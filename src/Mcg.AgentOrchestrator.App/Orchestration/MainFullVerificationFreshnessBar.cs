using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainFullVerificationFreshnessBar
{
    private const string Capability = "main-full-verification";
    private const int CompletedRecordLimit = 50;

    internal static CapabilityBar Create(OrchestratorWorkspace workspace, Action<string> progress) =>
        Create(workspace.RunEventStorePath, MainFullVerificationSettings.ReadIntervalSeconds(
            Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json"), progress));

    internal static CapabilityBar Create(string runEventStorePath, int intervalSeconds) =>
        new(Capability, "A completed main full verification delivers a verdict within 1.5 configured intervals.",
            now => Assess(ReadLatestDelivered(runEventStorePath), intervalSeconds, now));

    private static CapabilityBarResult Assess(MainFullVerificationRecord? latest, int intervalSeconds, DateTimeOffset now)
    {
        if (latest is null)
            return CapabilityBarResult.Unevaluable(
                $"no delivered main full verification record among the newest {CompletedRecordLimit} completed records (passed, passed-with-unconfirmed or failed)");
        if (latest.CompletedAt is not { } completedAt)
            return CapabilityBarResult.Unevaluable("latest delivered main full verification record has no completion timestamp");

        var age = now - completedAt;
        var threshold = TimeSpan.FromSeconds(1.5 * intervalSeconds);
        var evidence = FormattableString.Invariant(
            $"commit={latest.Commit} outcome={latest.Result?.Outcome} completed={completedAt:O} ageSeconds={age.TotalSeconds:0.###} thresholdSeconds={threshold.TotalSeconds:0.###} intervalSeconds={intervalSeconds}");
        return age > threshold ? CapabilityBarResult.Breached(evidence) : CapabilityBarResult.Clear(evidence);
    }

    private static MainFullVerificationRecord? ReadLatestDelivered(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        using var connection = SqliteStoreConnectionPolicy.Open(path, readOnly: true,
            SqliteStoreDurability.PreserveDefaults, foreignKeys: false, operationTag: "CapabilityHealth.MainFullVerification",
            busyTimeoutMilliseconds: 1_000, defaultTimeoutSeconds: 1);
        using var command = connection.CreateCommand();
        // Bound the indexed completion scan before looking at the unindexed status.
        command.CommandText = """
            SELECT status, payload_json FROM run_events
            WHERE event_type = 'conductor.main-full-verification' AND operation = 'completed'
            ORDER BY seq DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", CompletedRecordLimit);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0) || reader.GetString(0) is not ("passed" or MainFullVerificationResult.PassedWithUnconfirmed or "failed"))
                continue;

            return JsonSerializer.Deserialize<MainFullVerificationRecord>(reader.GetString(1))
                ?? throw new InvalidDataException("Delivered main full verification record is unreadable.");
        }

        return null;
    }
}
