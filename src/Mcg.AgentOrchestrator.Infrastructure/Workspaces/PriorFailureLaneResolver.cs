using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class PriorFailureLaneResolver
{
    private const string AttemptSuffix = ".attempt.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static IReadOnlyCollection<string>? ForAdmission(AcceptanceGateEngineSettings settings, string? attemptResultsPrefix) =>
        settings.PriorFailureLaneFirstEnabled ? Resolve(attemptResultsPrefix) : null;

    internal static IReadOnlyCollection<string> Resolve(string? attemptResultsPrefix)
    {
        try
        {
            var directory = Path.GetDirectoryName(attemptResultsPrefix);
            if (string.IsNullOrEmpty(directory))
                return [];

            var currentMetadata = Path.GetFileName(attemptResultsPrefix) + AttemptSuffix;
            var attempts = Directory.EnumerateFiles(directory, "*" + AttemptSuffix)
                .Where(path => !string.Equals(Path.GetFileName(path), currentMetadata, StringComparison.Ordinal))
                .Select(path => (Path: path, Metadata: ReadArtifact<AttemptMetadata>(path)))
                .Where(attempt => attempt.Metadata is { StartedAt: not null, Kind: null or AcceptanceAttemptResultRecord.GateDispatchKind })
                .OrderByDescending(attempt => attempt.Metadata!.StartedAt)
                .ThenByDescending(attempt => attempt.Path, StringComparer.Ordinal);

            foreach (var attempt in attempts)
            {
                var result = ReadArtifact<ConductorParallelAcceptanceRunArtifact>(attempt.Path[..^AttemptSuffix.Length] + ".result.json");
                if (result is not { Kind: "accepted", DispatchKind: AcceptanceAttemptResultRecord.GateDispatchKind, Acceptance: { Passed: false } failed })
                    continue;

                return (failed.UnmetCriteria ?? [])
                    .Where(check => check is { Passed: false, FailingTestIdentities: { } identities }
                        && identities.Any(identity => !string.IsNullOrWhiteSpace(identity)))
                    .Select(check => check.Name)
                    .ToHashSet(StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Historical evidence is optional for admission.
        }

        return [];
    }

    private static T? ReadArtifact<T>(string path) where T : class
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private sealed record AttemptMetadata(DateTimeOffset? StartedAt, string? Kind);
}
