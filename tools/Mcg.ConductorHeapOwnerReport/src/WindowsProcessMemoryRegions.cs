using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mcg.ConductorHeapOwnerReport;

internal sealed class WindowsProcessMemoryRegions : IDisposable
{
    internal const uint Image = 0x1000000;
    internal const uint Mapped = 0x40000;
    internal const uint Private = 0x20000;
    private const uint Commit = 0x1000;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessVmRead = 0x0010;
    private const uint ThreadQueryInformation = 0x0040;
    private const ushort Amd64 = 0x8664;
    private const int InvalidParameter = 87;
    private const uint StillActive = 259;
    private readonly SafeProcessHandle handle;

    internal WindowsProcessMemoryRegions(int pid)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Native memory reporting requires Windows x64 (unsupported platform).");

        handle = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, pid);
        try
        {
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == InvalidParameter)
                    throw new InvalidOperationException($"Process {pid} was not found or has exited.");
                throw Error("open process", pid, error);
            }
            EnsureRunning(pid);
            if (!IsWow64Process2(handle, out ushort machine, out ushort nativeMachine))
                throw Error("read architecture for process", pid);
            if (machine != 0 || nativeMachine != Amd64)
                throw new PlatformNotSupportedException($"Process {pid} is not a Windows x64 target.");
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal void EnsureRunning(int pid)
    {
        if (!GetExitCodeProcess(handle, out uint status))
            throw Error("read exit status for process", pid);
        if (status != StillActive)
            throw new InvalidOperationException($"Process {pid} has exited.");
    }

    internal IEnumerable<(AddressRange Range, uint Kind)> CommittedRegions(int pid)
    {
        GetNativeSystemInfo(out var info);
        ulong address = 0;
        while (address <= info.MaximumApplicationAddress)
        {
            var region = Query(address, pid);
            ulong end = checked(region.BaseAddress + region.RegionSize);
            if (end <= address || region.BaseAddress > address)
                throw new InvalidDataException($"VirtualQueryEx returned a discontinuous region for process {pid}.");
            if (region.State == Commit)
                yield return (new AddressRange(address, end), region.Type);
            address = end;
        }
    }

    internal IEnumerable<AddressRange> ThreadStacks(Process process)
    {
        int pid = process.Id;
        foreach (ProcessThread thread in process.Threads)
        {
            using (thread)
            {
                using var threadHandle = OpenThread(ThreadQueryInformation, false, (uint)thread.Id);
                if (threadHandle.IsInvalid)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error == InvalidParameter)
                        continue; // Thread exited after enumeration.
                    throw Error("open a thread of process", pid, error);
                }

                int status = NtQueryInformationThread(threadHandle, 0, out var basic,
                    Marshal.SizeOf<ThreadInformation>(), out _);
                if (ThreadExited(threadHandle))
                    continue;
                if (status != 0)
                    throw Error("read thread information for process", pid, (int)RtlNtStatusToDosError(status));
                if (basic.ProcessId != (ulong)pid)
                    continue; // A thread ID was reused after enumeration.

                // NT_TIB is the first part of the x64 TEB. The allocation base also
                // covers committed guard pages below the current stack limit.
                if (!ReadProcessMemory(handle, basic.Teb, out var tib, 24, out nuint bytesRead) || bytesRead != 24)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (ThreadExited(threadHandle))
                        continue;
                    throw Error("read thread stack bounds for process", pid, error);
                }
                if (tib.StackLimit >= tib.StackBase)
                    throw new InvalidDataException($"Invalid thread stack bounds in process {pid}.");

                var stack = Query(tib.StackBase - 1, pid);
                if (ThreadExited(threadHandle))
                    continue;
                if (stack.Type != Private || stack.AllocationBase > tib.StackLimit)
                    throw new InvalidDataException($"Thread stack allocation is unavailable in process {pid}.");
                yield return new AddressRange(stack.AllocationBase, tib.StackBase);
            }
        }
    }

    private static bool ThreadExited(SafeWaitHandle thread) =>
        GetExitCodeThread(thread, out uint status) && status != StillActive;

    private RegionInformation Query(ulong address, int pid)
    {
        if (VirtualQueryEx(handle, address, out var result, (nuint)Marshal.SizeOf<RegionInformation>()) == 0)
            throw Error("query memory regions for process", pid);
        return result;
    }

    private static InvalidOperationException Error(string action, int pid, int? code = null)
    {
        var error = new Win32Exception(code ?? Marshal.GetLastPInvokeError());
        return new InvalidOperationException($"Could not {action} {pid}: {error.Message} (Win32 error {error.NativeErrorCode}).", error);
    }

    public void Dispose() => handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct RegionInformation
    {
        public ulong BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public ulong RegionSize;
        public uint State, Protect, Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadInformation
    {
        public int ExitStatus;
        public nint Teb;
        public ulong ProcessId, ThreadId, AffinityMask;
        public int Priority, BasePriority;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadBounds
    {
        public ulong ExceptionList, StackBase, StackLimit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemInformation
    {
        public uint Architecture, PageSize;
        public ulong MinimumApplicationAddress, MaximumApplicationAddress, ActiveProcessorMask;
        public uint NumberOfProcessors, ProcessorType, AllocationGranularity;
        public ushort ProcessorLevel, ProcessorRevision;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint tid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process2(SafeProcessHandle process, out ushort machine, out ushort nativeMachine);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint status);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeThread(SafeWaitHandle thread, out uint status);

    [DllImport("kernel32.dll")]
    private static extern void GetNativeSystemInfo(out SystemInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(SafeProcessHandle process, ulong address, out RegionInformation information, nuint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, out ThreadBounds bounds, nuint length, out nuint bytesRead);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationThread(SafeWaitHandle thread, int informationClass, out ThreadInformation information, int length, out int returned);

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
}
