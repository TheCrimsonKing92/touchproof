namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class TestTamperGitReadRunner(
    Func<string[], string, TimeSpan, CancellationToken, Task<GoalAcceptanceVerifier.CommandResult>> runner,
    string worktreePath,
    AcceptanceGateEngineSettings engineSettings,
    CancellationToken cancellationToken,
    TimeProvider? timeProvider)
{
    internal const int MaxGitReadLimitSeconds = 120;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    internal TimeSpan Limit { get; } = TimeSpan.FromTicks(Math.Min(
        TimeSpan.FromSeconds(MaxGitReadLimitSeconds).Ticks, engineSettings.ResolveCheckTimeout(null).Ticks));

    internal async Task<GoalAcceptanceVerifier.CommandResult> RunAsync(string[] args)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var deadlineCancellation = new CancellationTokenSource();
        var runnerCancellation = new CancellationTokenSource();
        var startedAt = _clock.GetTimestamp();
        var deadline = Task.Delay(Limit, _clock, deadlineCancellation.Token);
        // Arm the deadline before dispatch so a runner blocked during launch is bounded too.
        var run = Task.Run(() => runner(args, worktreePath, Limit, runnerCancellation.Token), runnerCancellation.Token);

        try
        {
            var completed = await Task.WhenAny(deadline, run).WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (completed == deadline)
                throw CreateTimeout(args, _clock.GetElapsedTime(startedAt));

            GoalAcceptanceVerifier.CommandResult result;
            try
            {
                result = await run.ConfigureAwait(false);
            }
            catch (TimeoutException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw CreateTimeout(args, _clock.GetElapsedTime(startedAt), exception);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var elapsed = _clock.GetElapsedTime(startedAt);
            // An early TimedOut result retains the existing fallback. At the limit it is a read fault.
            if (result.TimedOut && elapsed >= Limit)
                throw CreateTimeout(args, elapsed);

            return result;
        }
        finally
        {
            deadlineCancellation.Cancel();
            if (run.IsCompleted)
            {
                _ = run.Exception;
                runnerCancellation.Dispose();
            }
            else
            {
                ObserveFault(run);
                ObserveFault(CancelRunnerAsync(runnerCancellation));
            }
        }
    }

    private TimeoutException CreateTimeout(string[] args, TimeSpan elapsed, Exception? cause = null)
    {
        var command = string.Join(' ', args.Select(OwnedProcessGroup.QuoteCommandArgument));
        return new TimeoutException(FormattableString.Invariant(
            $"test tamper git read timed out: elapsed={elapsed.TotalSeconds:F1}s; limit={Limit.TotalSeconds:F1}s; command={command}"), cause);
    }

    private static async Task CancelRunnerAsync(CancellationTokenSource source)
    {
        using (source)
            await source.CancelAsync().ConfigureAwait(false);
    }

    private static void ObserveFault(Task task) => _ = task.ContinueWith(
        static failed => { _ = failed.Exception; },
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);
}
