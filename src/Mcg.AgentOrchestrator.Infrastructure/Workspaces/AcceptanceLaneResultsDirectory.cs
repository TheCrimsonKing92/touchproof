using Mcg.AgentOrchestrator.Core;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using DotnetTestTelemetry = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.DotnetTestTelemetry;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record RetainedStreamFile(string Path, string Reason);

internal static class AcceptanceLaneResultsDirectory
{
    internal const string StreamFilePattern = "trx-stream-*.bin";
    private const int StreamDeleteMaxAttempts = 4;
    private const int StreamDeleteRetryDelayMilliseconds = 200;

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

    internal static IReadOnlyList<RetainedStreamFile> CompleteInvocation(string invocationTrxPath, string canonicalTrxPath) =>
        CompleteInvocation(invocationTrxPath, canonicalTrxPath, onSharingViolation: null);

    internal static IReadOnlyList<RetainedStreamFile> CompleteInvocation(
        string invocationTrxPath, string canonicalTrxPath, Action<string, int>? onSharingViolation)
    {
        var directory = Path.GetDirectoryName(invocationTrxPath)!;
        if (!Directory.Exists(directory))
            return [];

        var invocationTiming = LaneSlotTimingReader.PathFor(invocationTrxPath);
        if (File.Exists(invocationTiming))
            File.Move(invocationTiming, LaneSlotTimingReader.PathFor(canonicalTrxPath), overwrite: true);
        if (File.Exists(invocationTrxPath))
            File.Move(invocationTrxPath, canonicalTrxPath, overwrite: true);

        // The caller waits for this invocation's test host and progress monitor to
        // finish. A sibling invocation owns a different results directory.
        List<RetainedStreamFile>? retained = null;
        foreach (var stream in Directory.EnumerateFiles(Path.GetFullPath(directory), StreamFilePattern))
        {
            if (DeleteStreamWithRetry(stream, onSharingViolation) is { } reason)
                (retained ??= []).Add(new RetainedStreamFile(stream, reason));
        }
        return retained is null ? [] : retained.AsReadOnly();
    }

    internal static void CompleteInvocationAndReport(
        string invocationTrxPath, string canonicalTrxPath, string? goalId, string laneName,
        int? slotIndex, int? childProcessId, TimeSpan elapsed, TimeProvider timeProvider,
        IAcceptanceRunExecutionContext? executionContext)
    {
        foreach (var retained in CompleteInvocation(invocationTrxPath, canonicalTrxPath))
        {
            var now = timeProvider.GetUtcNow();
            var path = AcceptanceGateProgressReporter.QuoteProgressToken(retained.Path);
            var reason = AcceptanceGateProgressReporter.QuoteProgressToken(
                OneLineText.Flatten(retained.Reason, new(CollapseCrLf: false, ReplaceTab: false, ReplaceNel: false)));
            AcceptanceGateProgressReporter.Emit(new AcceptanceGateProgress(goalId, "trx-stream-retained", laneName,
                slotIndex, Environment.ProcessId, childProcessId, now, now, now, elapsed, 0, string.Empty),
                $"path={path} reason={reason}", executionContext);
        }
    }

    private static string? DeleteStreamWithRetry(string path, Action<string, int>? onSharingViolation)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return null;
            }
            catch (IOException exception) when (attempt < StreamDeleteMaxAttempts && (exception.HResult & 0xFFFF) is 32 or 33)
            {
                onSharingViolation?.Invoke(path, attempt);
                Thread.Sleep(StreamDeleteRetryDelayMilliseconds);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                              ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                return exception.Message;
            }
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
