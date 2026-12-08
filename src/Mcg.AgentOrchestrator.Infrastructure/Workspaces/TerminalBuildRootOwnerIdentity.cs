using System.ComponentModel;
using System.Diagnostics;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum TerminalBuildRootOwnerLiveness
{
    Live,
    Gone,
    Mismatched,
    Unknown
}

internal readonly record struct TerminalBuildRootOwnerInspection(TerminalBuildRootOwnerLiveness Liveness, string Evidence)
{
    internal bool ProtectsRoot => Liveness is TerminalBuildRootOwnerLiveness.Live or TerminalBuildRootOwnerLiveness.Unknown;
}

internal static class TerminalBuildRootOwnerIdentity
{
    private static readonly Lazy<DateTimeOffset> s_currentProcessStartedAt =
        new(ReadCurrentProcessStart, LazyThreadSafetyMode.PublicationOnly);

    internal static DateTimeOffset CurrentProcessStartedAt => s_currentProcessStartedAt.Value;

    internal static TerminalBuildRootOwnerInspection Inspect(int pid, DateTimeOffset? recordedStartedAt) =>
        Inspect(pid, recordedStartedAt, Observe);

    internal static TerminalBuildRootOwnerInspection Inspect(
        int pid, DateTimeOffset? recordedStartedAt, Func<int, bool, ProcessObservation> observe)
    {
        var owner = $"owner pid={pid}";
        var observed = observe(pid, recordedStartedAt.HasValue);

        if (observed.State is ProcessState.Absent or ProcessState.Exited)
            return new(TerminalBuildRootOwnerLiveness.Gone, $"{owner} {observed.Detail}");
        if (observed.State == ProcessState.Unverifiable)
            return new(TerminalBuildRootOwnerLiveness.Unknown, $"{owner} could not be verified ({observed.Detail})");
        if (recordedStartedAt is not { } recorded)
            return new(TerminalBuildRootOwnerLiveness.Live, $"{owner} is running (legacy lease)");
        if (observed.StartedAt is not { } startedAt)
            return new(TerminalBuildRootOwnerLiveness.Unknown, $"{owner} start time could not be read");
        if (startedAt != recorded)
            return new(TerminalBuildRootOwnerLiveness.Mismatched,
                $"{owner} start-time mismatch recorded={recorded:O} observed={startedAt:O}");

        return new(TerminalBuildRootOwnerLiveness.Live, $"{owner} start time matches {startedAt:O}");
    }

    // Existing sweep tests supply a PID probe. A running PID with no observed start time
    // can only establish liveness for a legacy lease.
    internal static Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> FromRunningProbe(Func<int, bool> isRunning) =>
        (pid, startedAt) => Inspect(pid, startedAt, (id, _) => isRunning(id)
            ? new(ProcessState.Running)
            : new(ProcessState.Absent, Detail: "was not found by the process probe"));

    private static ProcessObservation Observe(int pid, bool readStartTime)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return new(ProcessState.Absent, Detail: "does not exist");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return new(ProcessState.Unverifiable, Detail: ex.GetType().Name);
        }

        using (process)
        {
            try
            {
                if (process.HasExited)
                    return new(ProcessState.Exited, Detail: "has exited");

                return new(ProcessState.Running, readStartTime ? process.StartTime.ToUniversalTime() : null);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                return new(ProcessState.Unverifiable, Detail: ex.GetType().Name);
            }
        }
    }

    private static DateTimeOffset ReadCurrentProcessStart()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            throw new IOException("Could not read the current process start time for the goal build lease.", ex);
        }
    }

    internal enum ProcessState { Running, Absent, Exited, Unverifiable }

    internal readonly record struct ProcessObservation(ProcessState State, DateTimeOffset? StartedAt = null, string? Detail = null);
}
