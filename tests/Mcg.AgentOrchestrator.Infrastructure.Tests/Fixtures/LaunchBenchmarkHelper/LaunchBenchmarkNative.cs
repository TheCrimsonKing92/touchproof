using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

internal static class LaunchBenchmarkNative
{
    internal const uint CreateNoWindow = 0x08000000;
    private const uint CreationFlags = CreateNoWindow | 0x00000400 | 0x00080000;
    private const int UseStdHandles = 0x100;
    private const int ParentProcessAttribute = 0x00020000;
    private const int HandleListAttribute = 0x00020002;
    private const uint DuplicateCloseSource = 1, DuplicateSameAccess = 2;

    internal sealed record Request(string Application, string CommandLine, string Environment, string Directory);
    internal sealed record Result(long CreateTicks, int ExitCode, string Stdout, string Stderr);

    internal static Result Run(Request request, SafeProcessHandle? parent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stdin = CreateFileW("NUL", 0xC0000000, 3, 0, 3, 0x80, 0);
        if (stdin.IsInvalid) throw NativeError("CreateFileW(NUL)");
        using var stdout = OutputPipe();
        using var stderr = OutputPipe();
        using var process = Create(request, parent, [stdin, stdout.Child, stderr.Child], out var createTicks);

        // All parent-side writers must close before either reader can get EOF.
        stdout.Child.Dispose();
        stderr.Child.Dispose();
        using var terminate = cancellationToken.Register(() => TerminateProcess(process, 1));
        var (output, error) = ReadOutput(stdout.Reader, stderr.Reader, cancellationToken);
        if (WaitForSingleObject(process, uint.MaxValue) != 0) throw NativeError("WaitForSingleObject");
        if (!GetExitCodeProcess(process, out var exitCode)) throw NativeError("GetExitCodeProcess");
        cancellationToken.ThrowIfCancellationRequested();
        return new(createTicks, exitCode, output, error);
    }

    internal static (string Stdout, string Stderr) ReadOutput(
        StreamReader stdout, StreamReader stderr, CancellationToken cancellationToken)
    {
        var output = stdout.ReadToEndAsync(cancellationToken);
        var error = stderr.ReadToEndAsync(cancellationToken);
        Task.WhenAll(output, error).WaitAsync(cancellationToken).GetAwaiter().GetResult();
        return (output.Result, error.Result);
    }

    private static SafeProcessHandle Create(
        Request request, SafeProcessHandle? parent, SafeFileHandle[] stdio, out long createTicks)
    {
        var self = GetCurrentProcess();
        var parentHandle = parent?.DangerousGetHandle() ?? self;
        var count = parent is null ? 1 : 2;
        nint size = 0;
        _ = InitializeProcThreadAttributeList(0, count, 0, ref size);
        if (size == 0) throw NativeError("InitializeProcThreadAttributeList(size)");

        var copies = new nint[stdio.Length];
        var attributes = Marshal.AllocHGlobal(size);
        nint values = 0;
        var initialized = false;
        try
        {
            values = Marshal.AllocHGlobal((copies.Length + 1) * IntPtr.Size);
            if (!InitializeProcThreadAttributeList(attributes, count, 0, ref size))
                throw NativeError("InitializeProcThreadAttributeList");
            initialized = true;

            for (var i = 0; i < stdio.Length; i++)
            {
                if (!DuplicateHandle(self, stdio[i].DangerousGetHandle(), parentHandle,
                    out copies[i], 0, true, DuplicateSameAccess))
                    throw NativeError("DuplicateHandle(stdio)");
            }
            Marshal.Copy(copies, 0, values, copies.Length);
            SetAttribute(attributes, HandleListAttribute, values, copies.Length);
            if (parent is not null)
            {
                var parentValue = values + copies.Length * IntPtr.Size;
                Marshal.WriteIntPtr(parentValue, parentHandle);
                SetAttribute(attributes, ParentProcessAttribute, parentValue, 1);
            }

            var startup = new StartupInfoEx
            {
                Size = Marshal.SizeOf<StartupInfoEx>(),
                Flags = UseStdHandles,
                Stdin = copies[0],
                Stdout = copies[1],
                Stderr = copies[2],
                Attributes = attributes
            };
            var command = new StringBuilder(request.CommandLine);
            var before = Stopwatch.GetTimestamp();
            var created = CreateProcessW(request.Application, command, 0, 0, true,
                CreationFlags, request.Environment, request.Directory, ref startup, out var child);
            createTicks = Stopwatch.GetTimestamp() - before;
            if (!created) throw NativeError("CreateProcessW");
            using var thread = new SafeFileHandle(child.Thread, ownsHandle: true);
            return new SafeProcessHandle(child.Process, ownsHandle: true);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(values);
            Marshal.FreeHGlobal(attributes);
            foreach (var copy in copies)
            {
                if (copy == 0) continue;
                if (parent is null)
                    _ = CloseHandle(copy);
                else if (DuplicateHandle(parentHandle, copy, self, out var cleanup, 0, false,
                    DuplicateCloseSource | DuplicateSameAccess))
                    _ = CloseHandle(cleanup);
                // DUPLICATE_CLOSE_SOURCE closes the source even when duplication fails.
            }
            GC.KeepAlive(parent);
        }
    }

    private static void SetAttribute(nint list, int attribute, nint values, int count)
    {
        if (!UpdateProcThreadAttribute(list, 0, attribute, values, count * IntPtr.Size, 0, 0))
            throw NativeError($"UpdateProcThreadAttribute(0x{attribute:X})");
    }

    private static Pipe OutputPipe()
    {
        if (!CreatePipe(out var read, out var write, 0, 0)) throw NativeError("CreatePipe");
        try { return new(write, new StreamReader(new FileStream(read, FileAccess.Read), Encoding.UTF8)); }
        catch { read.Dispose(); write.Dispose(); throw; }
    }

    private sealed record Pipe(SafeFileHandle Child, StreamReader Reader) : IDisposable
    {
        public void Dispose()
        {
            Child.Dispose();
            Reader.Dispose();
        }
    }

    private static Win32Exception NativeError(string operation)
    {
        var code = Marshal.GetLastWin32Error();
        return new Win32Exception(code, $"{operation} failed ({code}): {new Win32Exception(code).Message}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        internal int Size;
        internal nint Reserved, Desktop, Title;
        internal int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        internal short Show, ReservedSize;
        internal nint ReservedBytes, Stdin, Stdout, Stderr, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal nint Process, Thread;
        internal uint ProcessId, ThreadId;
    }

    [DllImport("kernel32", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine,
        nint processAttributes, nint threadAttributes, bool inheritHandles, uint flags, string environment,
        string directory, ref StartupInfoEx startup, out ProcessInformation process);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nint attribute, nint value,
        nint size, nint previous, nint returnedSize);
    [DllImport("kernel32")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool DuplicateHandle(nint sourceProcess, nint source, nint targetProcess,
        out nint target, uint access, bool inherit, uint options);
    [DllImport("kernel32")]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32")]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint security, uint size);
    [DllImport("kernel32", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int exitCode);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
}
