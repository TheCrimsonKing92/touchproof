using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class HostAttributionReader : HostAttributionSampler.INativeReader, IDisposable
{
    private static readonly GateHostSampler.WindowsNativeReader HostReader = new();
    private readonly Dictionary<long, Dictionary<(int Pid, ulong Created), HostAttributionCounters>> _models = [];

    public HostAttributionCounters ReadHost()
    {
        var host = HostReader.ReadHost();
        var status = NtQuerySystemInformation(2, out var performance,
            (uint)Marshal.SizeOf<SystemPerformanceInformation>(), out var returned);
        var ioAvailable = status >= 0 && returned >= 24;
        return new(host.BusyTicks, host.CommitAvailable ? host.CommittedBytes : null, null,
            ioAvailable ? performance.ReadBytes : null, ioAvailable ? performance.WriteBytes : null);
    }

    public HostAttributionCounters ReadConductor() => ReadProcess(GetCurrentProcess(), out _);

    public HostAttributionSampler.GroupReading ReadGroup(ProcessOwnerRegistration entry)
    {
        if (entry.Final is { } final)
            return new(ToCounters(final, 0), ReadModel(entry, 0), Active: false, Available: true);

        using var named = entry.Handle is null && entry.JobName is { } name ? ProcessOwnerJobReader.Open(name) : null;
        var job = entry.Handle ?? named;
        if (job is null || ProcessOwnerJobReader.Read(job) is not { } counters)
            return new(default, default, Active: false, Available: false);

        ulong? commit = 0;
        ulong? modelCommit = 0;
        if (counters.ActiveProcesses > 0)
        {
            commit = OwnedProcessGroup.WindowsJob.TryGetActiveProcessIds(job, out var pids)
                ? ReadMembers(entry, job, pids, out modelCommit) : null;
            if (commit is null)
                modelCommit = null;
        }
        return new(ToCounters(counters, commit), ReadModel(entry, modelCommit),
            counters.ActiveProcesses > 0, Available: true);
    }

    private ulong? ReadMembers(ProcessOwnerRegistration entry, SafeFileHandle job, IReadOnlyList<int> pids,
        out ulong? modelCommit)
    {
        var modelPids = entry.Owner == ProcessOwnerKind.Worker ? ReadModelPids(entry) : [];
        ulong? commit = 0;
        modelCommit = 0;
        foreach (var pid in pids)
        {
            using var process = OpenProcess(0x1000, false, pid);
            if (process.IsInvalid)
            {
                if (Marshal.GetLastPInvokeError() != 87) // ERROR_INVALID_PARAMETER: PID has exited.
                    commit = null;
                continue;
            }
            if (!IsProcessInJob(process, job, out var member))
            {
                commit = null;
                continue;
            }
            if (!member)
                continue; // The PID was recycled outside the job.

            var handle = process.DangerousGetHandle();
            if (Array.IndexOf(modelPids, pid) < 0)
            {
                commit += ReadMemory(handle);
                continue;
            }

            // Keep counters rather than a process handle. Retaining an exited member can delay
            // the nested job's active-zero notification, which dispatch cleanup depends on.
            var reading = ReadProcess(handle, out var created);
            if (created != 0)
            {
                if (!_models.TryGetValue(entry.Id, out var counters))
                    _models.Add(entry.Id, counters = []);
                counters[(pid, created)] = reading;
            }
            commit += reading.CommittedBytes;
            modelCommit += reading.CommittedBytes;
        }
        return commit;
    }

    private HostAttributionCounters ReadModel(ProcessOwnerRegistration entry, ulong? commit)
    {
        if (!_models.TryGetValue(entry.Id, out var counters))
            return HostAttributionCounters.Zero with { CommittedBytes = commit };

        var total = HostAttributionCounters.Zero;
        foreach (var reading in counters.Values)
            total = total.Add(reading);
        return total with { ProcessesCreated = (ulong)counters.Count, CommittedBytes = commit };
    }

    private static int[] ReadModelPids(ProcessOwnerRegistration entry)
    {
        try
        {
            if (entry.HeartbeatPath is null)
                return [];
            using var stream = new FileStream(entry.HeartbeatPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var heartbeat = JsonDocument.Parse(stream);
            var root = heartbeat.RootElement;
            if (!root.TryGetProperty("pid", out var pid) || pid.GetInt32() != entry.DispatchPid ||
                !root.TryGetProperty("modelPids", out var models) || models.ValueKind != JsonValueKind.Array)
                return [];
            return models.Deserialize<int[]>() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }

    public void Forget(long id) => _models.Remove(id);

    public void Dispose() => _models.Clear();

    private static HostAttributionCounters ToCounters(ProcessOwnerJobCounters job, ulong? commit) =>
        new(job.CpuTicks, commit, job.ProcessesCreated, job.ReadBytes, job.WriteBytes);

    private static HostAttributionCounters ReadProcess(nint process, out ulong created)
    {
        var time = GetProcessTimes(process, out created, out var exit, out var kernel, out var user);
        var ioAvailable = GetProcessIoCounters(process, out var io);
        return new(time ? kernel + user : null, time && exit != 0 ? 0 : ReadMemory(process), 0,
            ioAvailable ? io.ReadBytes : null, ioAvailable ? io.WriteBytes : null);
    }

    private static ulong? ReadMemory(nint process)
    {
        var size = (uint)Marshal.SizeOf<ProcessMemoryCounters>();
        return K32GetProcessMemoryInfo(process, out var memory, size) ? (ulong)memory.PrivateUsage : null;
    }

    // The leading fields are stable across supported Windows versions. Reserve space for appended fields.
    [StructLayout(LayoutKind.Explicit, Size = 1024)]
    private struct SystemPerformanceInformation
    {
        [FieldOffset(8)] public ulong ReadBytes;
        [FieldOffset(16)] public ulong WriteBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQuerySystemInformation(int kind, out SystemPerformanceInformation information,
        uint length, out uint returned);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(nint process, out ulong creation, out ulong exit, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(nint process, out ProcessMemoryCounters counters, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);
}
