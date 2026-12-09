using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

// The local scheduler holds each resource from lane admission through execution cleanup.
internal sealed class InfrastructureShardResources
{
    private readonly HashSet<string> _activeKeys = new(StringComparer.OrdinalIgnoreCase);

    internal bool CanReserve(Check check) => check.ExclusiveResourceKeys.All(key => !_activeKeys.Contains(key.Trim()));

    internal IReadOnlyList<string> Reserve(Check check)
    {
        var keys = OrderKeys(check.ExclusiveResourceKeys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var key in keys)
            if (!_activeKeys.Add(key))
                throw new InvalidOperationException($"Infrastructure shard scheduler reserved active resource key '{key}' twice.");
        return keys;
    }

    internal void Release(IReadOnlyList<string> keys)
    {
        foreach (var key in keys)
            if (!_activeKeys.Remove(key))
                throw new InvalidOperationException($"Infrastructure shard scheduler released inactive resource key '{key}'.");
    }

    internal static IReadOnlyList<string> OrderKeys(IEnumerable<string> keys) =>
        keys.Select(key => key.Trim()).Order(StringComparer.OrdinalIgnoreCase)
            .ThenBy(key => key, StringComparer.Ordinal).ToArray();

    internal static string ResolveResultsDirectory(DotnetBuildEnvironment environment, string? attemptPrefix)
    {
        var attemptDirectory = string.IsNullOrWhiteSpace(attemptPrefix) ? null : Path.GetDirectoryName(attemptPrefix);
        return string.IsNullOrWhiteSpace(attemptDirectory)
            ? Path.Combine(environment.ArtifactsPath, "TestResults") : attemptDirectory;
    }

    internal static void VerifyPrebuiltMtpArtifacts(IReadOnlyList<Check> checks,
        DotnetTestBuildPhase buildPhase, AcceptanceGateEngineSettings settings)
    {
        var environment = buildPhase.BuildEnvironment
            ?? throw new InvalidOperationException("Infrastructure shard prebuild completed without recording its build environment.");
        foreach (var path in checks.Select(check => settings.ResolveMtpInvocation(check.Project))
            .DistinctBy(invocation => invocation.Project, StringComparer.OrdinalIgnoreCase)
            .SelectMany(invocation => invocation.ResolveRequiredBuildArtifacts(environment))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path))
                throw new InvalidDataException($"Infrastructure shard prebuild did not produce configured MTP artifact '{path}'.");
        }
    }
}
