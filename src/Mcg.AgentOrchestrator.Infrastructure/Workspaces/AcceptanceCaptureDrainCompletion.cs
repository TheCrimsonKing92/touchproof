using CaptureLimitResult = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.CaptureLimitResult;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal readonly record struct AcceptanceCaptureDrainCompletion(
    IReadOnlyList<CaptureLimitResult> Results, bool CaptureIncomplete)
{
    internal long GetWrittenBytes(int index)
    {
        var capture = Results[index];
        return capture.Incomplete
            ? capture.WrittenBytes
            : AcceptanceBestEffortFileOperations.TryGetFileLength(capture.Path);
    }

    internal static async Task<AcceptanceCaptureDrainCompletion> CompleteAsync(
        Task<CaptureLimitResult>[] captureDrains,
        CancellationTokenSource captureDrainCts,
        IReadOnlyList<Stream> captureSources,
        string? commandLine,
        string[] capturePaths,
        Action killProcessTree,
        TimeSpan drainTimeout,
        TextWriter diagnostics)
    {
        var allDrains = Task.WhenAll(captureDrains);
        try
        {
            return new(await allDrains.WaitAsync(drainTimeout).ConfigureAwait(false), CaptureIncomplete: false);
        }
        catch (TimeoutException)
        {
            await captureDrainCts.CancelAsync().ConfigureAwait(false);
            try { killProcessTree(); } catch { /* best effort */ }
            GoalAcceptanceVerifierCaptureCustody.DisposeCaptureSources(captureSources);
            var unfinished = commandLine is null
                ? "suppressed"
                : string.Join(' ', capturePaths.Where((_, index) => !captureDrains[index].IsCompleted)
                    .Select(FormatCaptureDiagnosticToken));
            diagnostics.WriteLine(
                $"ACCEPTANCE_CAPTURE_DRAIN_INCOMPLETE command={FormatCaptureDiagnosticToken(commandLine ?? "suppressed")} unfinished={unfinished}");
        }

        try
        {
            return new(await allDrains.WaitAsync(drainTimeout).ConfigureAwait(false), CaptureIncomplete: false);
        }
        catch (TimeoutException)
        {
            ObserveCaptureFault(allDrains);
            var results = new CaptureLimitResult[captureDrains.Length];
            for (var index = 0; index < captureDrains.Length; index++)
            {
                var drain = captureDrains[index];
                if (drain.IsCompleted)
                {
                    try
                    {
                        results[index] = await drain.ConfigureAwait(false);
                        continue;
                    }
                    catch (TimeoutException)
                    {
                        // A drain can also report its own timeout.
                    }
                }
                else
                {
                    ObserveCaptureFault(drain);
                }

                var path = capturePaths[index];
                results[index] = new(path, AcceptanceBestEffortFileOperations.TryGetFileLength(path),
                    LimitReached: false, Incomplete: true);
            }

            return new(results, results.Any(result => result.Incomplete));
        }
    }

    private static string FormatCaptureDiagnosticToken(string value) =>
        AcceptanceGateProgressReporter.QuoteProgressToken(value.ReplaceLineEndings("\\n"));

    private static void ObserveCaptureFault(Task drain) =>
        _ = drain.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
