namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class BoundedConsoleQuery(
    Func<bool> hasConsoleWindow,
    Func<bool> attachedToConsole,
    TimeProvider timeProvider,
    Func<ManualResetEventSlim, TimeSpan, bool> waitForCompletion)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(100);

    private Probe? _outstanding;

    internal BoundedConsoleQuery(Func<bool> hasConsoleWindow, Func<bool> attachedToConsole)
        : this(hasConsoleWindow, attachedToConsole, TimeProvider.System,
            static (completion, remaining) => completion.Wait(remaining))
    {
    }

    internal ConsoleAnswer Query(bool includeAttachment)
    {
        var started = timeProvider.GetTimestamp();
        var probe = new Probe();
        if (Interlocked.CompareExchange(ref _outstanding, probe, null) is not null)
            return ConsoleAnswer.Fallback;

        try
        {
            var worker = new Thread(() => RunProbe(probe, includeAttachment, started))
            {
                IsBackground = true,
                Name = "child-console-query"
            };
            worker.UnsafeStart();
        }
        catch (Exception error) when (error is OutOfMemoryException or ThreadStartException)
        {
            Interlocked.Exchange(ref _outstanding, null);
            return ConsoleAnswer.Fallback;
        }

        var remaining = Deadline - timeProvider.GetElapsedTime(started);
        return probe.Completed.IsSet || (remaining > TimeSpan.Zero && waitForCompletion(probe.Completed, remaining))
            ? probe.Answer
            : ConsoleAnswer.Fallback;
    }

    private void RunProbe(Probe probe, bool includeAttachment, long started)
    {
        try
        {
            var hasWindow = hasConsoleWindow();
            var attached = includeAttachment && !hasWindow && attachedToConsole();
            if (timeProvider.GetElapsedTime(started) < Deadline)
                probe.Answer = new ConsoleAnswer(hasWindow, attached);
        }
        catch (Exception)
        {
            // A failed probe leaves both answers at their conservative defaults.
        }
        finally
        {
            // Only the worker releases the slot after the native queries have returned.
            Interlocked.Exchange(ref _outstanding, null);
            probe.Completed.Set();
        }
    }

    private sealed class Probe
    {
        // The caller can time out while the worker still owns this signal.
        internal ManualResetEventSlim Completed { get; } = new();
        internal ConsoleAnswer Answer { get; set; } = ConsoleAnswer.Fallback;
    }
}

internal readonly record struct ConsoleAnswer(bool HasWindow, bool Attached)
{
    internal static readonly ConsoleAnswer Fallback = new(false, false);
}
