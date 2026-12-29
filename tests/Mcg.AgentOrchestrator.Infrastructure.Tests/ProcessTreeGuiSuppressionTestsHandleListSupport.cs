using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class ProcessTreeGuiSuppressionTestsHandleListSupport
{
    internal static ProcessStartInfo Probe(string root, params string[] args)
    {
        var info = new ProcessStartInfo(ProcessTreeGuiSuppressionTestsProcessErrorMode.ProbeExecutable())
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        PinEnvironment(info, root);
        info.ArgumentList.Add("--handle-list-probe");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    internal static void PinEnvironment(ProcessStartInfo info, string root) =>
        ProcessTreeGuiSuppressionTestsProcessErrorMode.PinEnvironment(info, root);

    internal static string DescribeProbeChild(HandleListLaunchedProcess child) =>
        DescribeProbeChild(child.WaitForExit, () => child.ExitCode, child.StandardError);

    internal static string DescribeProbeChild(Process child) =>
        DescribeProbeChild(child.WaitForExit, () => child.ExitCode, child.StandardError);

    private static string DescribeProbeChild(Func<int, bool> waitForExit, Func<int> exitCode, StreamReader error)
    {
        // Drain while waiting so a full pipe cannot prevent a crashing probe from exiting.
        var read = Task.Run(error.ReadToEnd);
        int? code = waitForExit(5_000) ? exitCode() : null;
        try
        {
            return FormatProbeExit(code, read.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult());
        }
        catch (TimeoutException)
        {
            return FormatProbeExit(code, "<stderr read timed out>");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return FormatProbeExit(code, $"<stderr unavailable: {ex.GetType().Name}>");
        }
    }

    internal static string FormatProbeExit(int? exitCode, string stderr)
    {
        var exit = exitCode is int code ? $"exitCode=0x{unchecked((uint)code):X8} ({code})" : "exit=running";
        return $"Probe {exit} stderr={(stderr.Length == 0 ? "<empty>" : stderr)}";
    }

    internal static SafeFileHandle Duplicate(IntPtr sourceProcess, IntPtr value)
    {
        if (!DuplicateHandle(sourceProcess, value, new IntPtr(-1), out var duplicate, 0, false, 2))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return duplicate;
    }
    internal static SafeFileHandle InheritableSentinel()
    {
        var attributes = new Attributes { Size = Marshal.SizeOf<Attributes>(), Inherit = true };
        var result = CreateEventW(ref attributes, true, false, null);
        if (result.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return result;
    }
    internal static SafeProcessHandle OpenForDuplication(int pid)
    {
        var handle = OpenProcess(0x40, false, pid);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }
    internal static bool Same(SafeFileHandle a, SafeFileHandle b) => CompareObjectHandles(a, b);
    internal static void Stop(HandleListLaunchedProcess? child)
    {
        if (child is null) return;
        try { if (!child.HasExited) child.Kill(true); child.WaitForExit(60_000); }
        finally { child.Dispose(); }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Attributes { internal int Size; internal IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] internal bool Inherit; }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess,
        out SafeFileHandle target, uint access, bool inherit, uint options);
    [DllImport("kernelbase.dll")] private static extern bool CompareObjectHandles(SafeFileHandle a, SafeFileHandle b);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateEventW(ref Attributes attributes, bool manual, bool initial, string? name);
}
