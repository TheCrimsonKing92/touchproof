using Mcg.AgentOrchestrator.Core;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using DotnetTestTelemetry = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.DotnetTestTelemetry;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceLaneResultsDirectory
{
    internal const string StreamFilePattern = "trx-stream-*.bin";
    private static readonly TimeSpan OwnedExitTimeout = TimeSpan.FromSeconds(5);

    internal static (string[] Arguments, string TrxPath) PrepareInvocation(
        AcceptanceManifestCheck check,
        DotnetBuildEnvironment environment,
        DotnetTestTelemetry telemetry,
        AcceptanceGateEngineSettings settings,
        Func<AcceptanceManifestCheck, string, IEnumerable<string>> translateFilter,
        IAcceptanceRunExecutionContext? executionContext,
        Action releaseExecutionLock)
    {
        var invocationTrxPath = InvocationTrxPath(telemetry.Paths[0]);
        var invocation = telemetry with { Paths = [invocationTrxPath] };
        var arguments = AcceptanceCheckCommandBuilder.BuildMtpTestArguments(check, settings, environment, invocation,
            AcceptanceCheckCommandBuilder.NeedsUnattendedHostIntegrationExclusion(check), translateFilter);
        AcceptanceGateIntegrityNormalizer.PrepareBuildArtifacts(environment, executionContext, managedImagePaths: [arguments[1]]);
        releaseExecutionLock();
        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(telemetry, executionContext);
        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(invocation);
        return (arguments, invocationTrxPath);
    }

    internal static string InvocationTrxPath(string canonicalTrxPath) =>
        Path.Combine(Path.GetDirectoryName(canonicalTrxPath)!, $"mtp-{Guid.NewGuid():N}", Path.GetFileName(canonicalTrxPath));

    internal static void CompleteInvocation(
        string invocationTrxPath, string canonicalTrxPath,
        AcceptanceStreamCleanupLedger cleanup, TimeProvider timeProvider, Func<TimeSpan, bool>? waitForOwnedExit = null)
    {
        var directory = Path.GetDirectoryName(invocationTrxPath)!;
        if (!Directory.Exists(directory))
            return;

        var ownedTreeExited = waitForOwnedExit?.Invoke(OwnedExitTimeout) ?? true;
        var invocationTiming = LaneSlotTimingReader.PathFor(invocationTrxPath);
        if (File.Exists(invocationTiming))
            File.Move(invocationTiming, LaneSlotTimingReader.PathFor(canonicalTrxPath), overwrite: true);
        if (File.Exists(invocationTrxPath))
            File.Move(invocationTrxPath, canonicalTrxPath, overwrite: true);

        foreach (var stream in Directory.EnumerateFiles(Path.GetFullPath(directory), StreamFilePattern))
        {
            var reason = ownedTreeExited
                ? AcceptanceStreamCleanupLedger.TryDelete(stream)
                : "Owned lane process exit was not confirmed before stream cleanup.";
            if (reason is not null)
                cleanup.Record(stream, reason, timeProvider.GetUtcNow());
        }
    }

    internal static string? FromArguments(IReadOnlyList<string> arguments)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            if (!string.Equals(arguments[index], "--results-directory", StringComparison.OrdinalIgnoreCase))
                continue;

            return index + 1 < arguments.Count && !string.IsNullOrWhiteSpace(arguments[index + 1])
                ? arguments[index + 1]
                : null;
        }

        return null;
    }

    internal static IAcceptanceLaneProgressProbe? ProbeFor(IReadOnlyList<string> arguments) =>
        FromArguments(arguments) is { } directory ? new TrxStreamProgressProbe(directory) : null;
}
