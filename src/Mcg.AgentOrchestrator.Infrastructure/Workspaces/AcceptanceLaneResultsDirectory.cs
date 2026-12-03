using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using DotnetTestTelemetry = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.DotnetTestTelemetry;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceLaneResultsDirectory
{
    internal const string StreamFilePattern = "trx-stream-*.bin";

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

    internal static void CompleteInvocation(string invocationTrxPath, string canonicalTrxPath)
    {
        var directory = Path.GetDirectoryName(invocationTrxPath)!;
        if (!Directory.Exists(directory))
            return;

        var invocationTiming = LaneSlotTimingReader.PathFor(invocationTrxPath);
        if (File.Exists(invocationTiming))
            File.Move(invocationTiming, LaneSlotTimingReader.PathFor(canonicalTrxPath), overwrite: true);
        if (File.Exists(invocationTrxPath))
            File.Move(invocationTrxPath, canonicalTrxPath, overwrite: true);

        // The caller waits for this invocation's test host and progress monitor to
        // finish. A sibling invocation owns a different results directory.
        foreach (var stream in Directory.EnumerateFiles(directory, StreamFilePattern))
            File.Delete(stream);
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
