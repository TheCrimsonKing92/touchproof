using System.Runtime.ExceptionServices;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class BoundedConsoleCodePageRead(
    Func<(uint Input, uint Output)?> read,
    TimeProvider timeProvider,
    Func<ManualResetEventSlim, TimeSpan, bool> waitForCompletion)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(100);
    private int _outstanding;

    internal BoundedConsoleCodePageRead(Func<(uint Input, uint Output)?> read)
        : this(read, TimeProvider.System, static (completion, remaining) => completion.Wait(remaining))
    {
    }

    // A completed null reading is distinct from a timeout or a busy reader.
    internal bool TryRead(out (uint Input, uint Output)? reading)
    {
        reading = null;
        var started = timeProvider.GetTimestamp();
        if (Interlocked.CompareExchange(ref _outstanding, 1, 0) != 0)
            return false;

        Probe probe;
        try
        {
            probe = new Probe();
            var worker = new Thread(() => RunProbe(probe, started))
            {
                IsBackground = true,
                Name = "console-code-page-read"
            };
            worker.UnsafeStart();
        }
        catch (Exception error) when (error is OutOfMemoryException or ThreadStartException)
        {
            Interlocked.Exchange(ref _outstanding, 0);
            return false;
        }

        var remaining = Deadline - timeProvider.GetElapsedTime(started);
        if (!probe.Completed.IsSet && (remaining <= TimeSpan.Zero || !waitForCompletion(probe.Completed, remaining)))
            return false;
        if (!probe.FinishedWithinDeadline)
            return false;

        probe.Error?.Throw();
        reading = probe.Reading;
        return true;
    }

    private void RunProbe(Probe probe, long started)
    {
        try
        {
            probe.Reading = read();
        }
        catch (Exception error)
        {
            probe.Error = ExceptionDispatchInfo.Capture(error);
        }
        finally
        {
            probe.FinishedWithinDeadline = timeProvider.GetElapsedTime(started) < Deadline;
            // Release the slot only after the reader has returned or thrown.
            Interlocked.Exchange(ref _outstanding, 0);
            probe.Completed.Set();
        }
    }

    private sealed class Probe
    {
        // The worker may still need to signal after the caller times out.
        internal ManualResetEventSlim Completed { get; } = new();
        internal bool FinishedWithinDeadline { get; set; }
        internal (uint Input, uint Output)? Reading { get; set; }
        internal ExceptionDispatchInfo? Error { get; set; }
    }
}
