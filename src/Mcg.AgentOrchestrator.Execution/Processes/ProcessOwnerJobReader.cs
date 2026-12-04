using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class ProcessOwnerJobReader
{
    internal static SafeFileHandle Open(string name) => OpenJobObjectW(0x0004, false, name);

    internal static bool Contains(SafeFileHandle job, int pid)
    {
        using var process = OpenProcess(0x1000, false, pid);
        return !process.IsInvalid && IsProcessInJob(process, job, out var member) && member;
    }

    internal static ProcessOwnerJobCounters? Read(SafeFileHandle job)
    {
        if (job.IsInvalid || !QueryInformationJobObject(job, 8, out var info, (uint)Marshal.SizeOf<Accounting>(), 0))
            return null;

        return new(info.User + info.Kernel, info.Total, info.ReadBytes, info.WriteBytes, info.Active);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public ulong User, Kernel, PeriodUser, PeriodKernel;
        public uint Faults, Total, Active, Terminated;
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle OpenJobObjectW(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, string name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job,
        [MarshalAs(UnmanagedType.Bool)] out bool member);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting info, uint length, nint returned);
}
