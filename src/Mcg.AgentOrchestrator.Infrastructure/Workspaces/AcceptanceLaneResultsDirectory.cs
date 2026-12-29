using Mcg.AgentOrchestrator.Core;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using DotnetTestTelemetry = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.DotnetTestTelemetry;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceLaneResultsDirectory
{
    internal const string StreamFilePattern = "trx-stream-*.bin";
    private const int SharingViolationHResult = unchecked((int)0x80070020);
    private const int StreamDeleteMaxAttempts = 4;
    private static readonly TimeSpan StreamDeleteRetryDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan OwnedExitTimeout = TimeSpan.FromSeconds(5);

    internal sealed record RetainedStreamFile(string Path, string Reason);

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
            AcceptanceCheckCommandBuilder.NeedsUnattendedHostIntegrationExclusion(check), translateFilter,
            excludeFullVerificationOnly: executionContext?.ExcludeFullVerificationOnly ?? true);
        AcceptanceGateIntegrityNormalizer.PrepareBuildArtifacts(environment, executionContext, managedImagePaths: [arguments[1]]);
        releaseExecutionLock();
        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(telemetry, executionContext);
        GoalAcceptanceVerifierTestTelemetry.PrepareTestTelemetryForRun(invocation);
        return (arguments, invocationTrxPath);
    }

    internal static string InvocationTrxPath(string canonicalTrxPath) =>
        Path.Combine(Path.GetDirectoryName(canonicalTrxPath)!, $"mtp-{Guid.NewGuid():N}", Path.GetFileName(canonicalTrxPath));

    internal static IReadOnlyList<RetainedStreamFile> CompleteInvocation(
        string invocationTrxPath, string canonicalTrxPath,
        AcceptanceStreamCleanupLedger cleanup, TimeProvider timeProvider, Func<TimeSpan, bool> waitForOwnedExit,
        Action<string, int>? onSharingViolation = null)
    {
        var directory = Path.GetDirectoryName(invocationTrxPath)!;
        if (!Directory.Exists(directory))
            return [];

        var ownedTreeExited = waitForOwnedExit(OwnedExitTimeout);
        var invocationTiming = LaneSlotTimingReader.PathFor(invocationTrxPath);
        if (File.Exists(invocationTiming))
            File.Move(invocationTiming, LaneSlotTimingReader.PathFor(canonicalTrxPath), overwrite: true);
        if (File.Exists(invocationTrxPath))
            File.Move(invocationTrxPath, canonicalTrxPath, overwrite: true);

        List<RetainedStreamFile>? retained = null;
        foreach (var stream in Directory.EnumerateFiles(Path.GetFullPath(directory), StreamFilePattern))
        {
            var reason = ownedTreeExited
                ? TryDeleteStreamWithRetry(stream, onSharingViolation)
                : AcceptanceStreamCleanupLedger.UnconfirmedExitReason;
            if (reason is null)
                continue;

            (retained ??= []).Add(new(stream, reason));
            cleanup.Record(stream, reason, timeProvider.GetUtcNow(), ownedTreeExited);
        }

        return retained is null ? [] : retained.AsReadOnly();
    }

    private static string? TryDeleteStreamWithRetry(string path, Action<string, int>? onSharingViolation)
    {
        // Only a sharing violation with attempts left reaches the next iteration.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return null;
            }
            catch (IOException exception) when (exception.HResult == SharingViolationHResult && attempt < StreamDeleteMaxAttempts)
            {
                onSharingViolation?.Invoke(path, attempt);
                Thread.Sleep(StreamDeleteRetryDelay);
            }
            catch (DirectoryNotFoundException)
            {
                return null; // Attempt-directory cleanup already removed the stream.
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
