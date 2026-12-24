namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class BoundedWindowsConsoleStateProbe(
    Func<WindowsConsoleObservation> read,
    TimeProvider timeProvider,
    Func<ManualResetEventSlim, TimeSpan, bool> waitForCompletion)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(100);
    private int _outstanding;

    internal BoundedWindowsConsoleStateProbe(Func<WindowsConsoleObservation> read)
        : this(read, TimeProvider.System, static (completion, remaining) => completion.Wait(remaining))
    {
    }

    internal WindowsConsoleObservation Read()
    {
        if (Interlocked.CompareExchange(ref _outstanding, 1, 0) != 0)
            return default;

        Probe probe;
        long started;
        try
        {
            started = timeProvider.GetTimestamp();
            probe = new Probe();
            var worker = new Thread(() => RunProbe(probe, started))
            {
                IsBackground = true,
                Name = "loop-handoff-console-state-probe"
            };
            worker.UnsafeStart();
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref _outstanding, 0);
            return default;
        }

        try
        {
            if (!probe.Completed.IsSet)
            {
                var remaining = Deadline - timeProvider.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero || !waitForCompletion(probe.Completed, remaining))
                    return default;
            }

            return probe.Observation;
        }
        catch (Exception)
        {
            return default;
        }
    }

    private void RunProbe(Probe probe, long started)
    {
        try
        {
            var observation = read();
            if (timeProvider.GetElapsedTime(started) < Deadline)
                probe.Observation = observation;
        }
        catch (Exception)
        {
            // Console diagnostics are best effort.
        }
        finally
        {
            // The native read owns the slot even after its caller stops waiting.
            Interlocked.Exchange(ref _outstanding, 0);
            probe.Completed.Set();
        }
    }

    private sealed class Probe
    {
        // The worker may still need to signal after the caller returns.
        internal ManualResetEventSlim Completed { get; } = new();
        internal WindowsConsoleObservation Observation { get; set; }
    }
}

internal readonly record struct WindowsConsoleObservation(bool WindowPresent, bool Attached, bool Visible);
