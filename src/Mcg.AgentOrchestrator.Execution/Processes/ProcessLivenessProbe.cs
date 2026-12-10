using System.ComponentModel;
using System.Diagnostics;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum ProcessLiveness
{
    Live,
    Exited,
    Unknown
}

internal static class ProcessLivenessProbe
{
    private const int ErrorAccessDenied = 5;

    internal static ProcessLiveness Probe(int processId, DateTimeOffset? expectedStartedAt = null)
    {
        if (processId <= 0)
            return ProcessLiveness.Exited;

        Process process;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            return ProcessLiveness.Exited;
        }

        using (process)
        {
            return Classify(expectedStartedAt, () => process.HasExited,
                () => new DateTimeOffset(process.StartTime.ToUniversalTime()));
        }
    }

    internal static ProcessLiveness Classify(
        DateTimeOffset? expectedStartedAt,
        Func<bool> readHasExited,
        Func<DateTimeOffset> readStartedAt)
    {
        try
        {
            if (readHasExited())
                return ProcessLiveness.Exited;
        }
        catch (InvalidOperationException)
        {
            return ProcessLiveness.Exited;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == ErrorAccessDenied)
        {
            // The PID lookup succeeded. Continue with the identity check when required.
        }

        if (expectedStartedAt is null)
            return ProcessLiveness.Live;

        try
        {
            // DateTimeOffset equality compares UTC instants.
            return readStartedAt() == expectedStartedAt.Value ? ProcessLiveness.Live : ProcessLiveness.Exited;
        }
        catch (InvalidOperationException)
        {
            return ProcessLiveness.Exited;
        }
        catch (Exception exception) when (exception is Win32Exception or NotSupportedException)
        {
            return ProcessLiveness.Unknown;
        }
    }
}
