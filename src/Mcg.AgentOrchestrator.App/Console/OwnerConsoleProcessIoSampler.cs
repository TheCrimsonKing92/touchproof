using System.Runtime.InteropServices;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerConsoleProcessIoSampler(Func<(ulong Read, ulong Write)?>? reader = null)
{
    internal (ulong Read, ulong Write)? Sample()
    {
        try
        {
            return reader is null ? ReadProcessBytes() : reader();
        }
        catch
        {
            return null;
        }
    }

    private static (ulong Read, ulong Write)? ReadProcessBytes() =>
        OperatingSystem.IsWindows() && GetProcessIoCounters(GetCurrentProcess(), out var counters)
            ? (counters.ReadTransferCount, counters.WriteTransferCount)
            : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);
}
