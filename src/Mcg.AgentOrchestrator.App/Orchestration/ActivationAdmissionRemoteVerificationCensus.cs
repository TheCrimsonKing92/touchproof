using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ActivationAdmissionRemoteVerificationCensus
{
    internal const string FileName = "remote-liveness.json";
    internal sealed record Record(int Version, DateTimeOffset? AcceptedAt, DateTimeOffset? LastPollAt,
        DateTimeOffset? HeartbeatAt, int LeaseSeconds)
    {
        internal bool IsLive(DateTimeOffset now)
        {
            if (Version != 1 || AcceptedAt is not { } accepted || accepted > now || LeaseSeconds <= 0 ||
                LastPollAt < accepted || HeartbeatAt < accepted || LastPollAt > now || HeartbeatAt > now)
                return false;

            var newest = LastPollAt is null || HeartbeatAt > LastPollAt ? HeartbeatAt : LastPollAt;
            return newest is { } observed && now - observed <= TimeSpan.FromSeconds(LeaseSeconds);
        }
    }

    internal static bool TryWrite(string folder, Record record)
    {
        var path = Path.Combine(folder, FileName);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(temporary, JsonSerializer.Serialize(record));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return false;
        }
    }

    internal static void Remove(string folder) => TryDelete(Path.Combine(folder, FileName));

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static int CountLive(string? stateDirectory, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(stateDirectory)) return 0;
        var count = 0;
        try
        {
            var root = Path.Combine(stateDirectory, "main-verification-remote");
            foreach (var folder in Directory.EnumerateDirectories(root, "mv-*"))
            {
                var path = Path.Combine(folder, FileName);
                if (!File.Exists(path)) continue;
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (JsonSerializer.Deserialize<Record>(stream)?.IsLive(now) == true) count++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    // A single inaccessible or malformed receipt cannot obscure other attempts.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Keep any observations made before enumeration failed.
        }
        return count;
    }

    internal static ActivationAdmissionLiveGateTally Evaluate(
        IReadOnlyList<ConductorParallelAcceptanceAttempt> activeAttempts,
        IReadOnlyList<GateLoadContextProbe.LiveGateOccupant> liveGates, string? stateDirectory, DateTimeOffset now)
    {
        var local = ActivationAdmissionPreparingAttemptCensus.Evaluate(activeAttempts, liveGates, now);
        return ActivationAdmissionAccumulator.Current.Value is null ? local : AddTo(local, stateDirectory, now);
    }

    internal static ActivationAdmissionLiveGateTally AddTo(ActivationAdmissionLiveGateTally tally,
        string? stateDirectory, DateTimeOffset now) =>
        tally with { Preparing = tally.Preparing + CountLive(stateDirectory, now) };
}
