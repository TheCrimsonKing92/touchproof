using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class ConductorStartupMemoryRelease
{
    private const string Phase = "startup-memory-release";
    private const string CompletedLinePrefix = "STARTUP_COMPLETE phase=" + Phase + " ";
    private const string WarningLinePrefix = "STARTUP_WARNING phase=" + Phase + " ";

    internal static (long PrivateBytesBefore, long PrivateBytesAfter)? Release(Action<string> emit,
        Func<long>? readPrivateBytes = null, Func<string?>? trimWorkingSet = null)
    {
        readPrivateBytes ??= ReadPrivateBytes;
        trimWorkingSet ??= TrimWorkingSet;
        var started = Stopwatch.GetTimestamp();
        var step = "sample-private-bytes";
        try
        {
            var before = readPrivateBytes();

            step = "collect";
            // Aggressive collection decommits unused heap memory before returning.
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            string? trimWarning;
            try
            {
                trimWarning = trimWorkingSet();
            }
            catch (Exception ex)
            {
                trimWarning = $"exception={ex.GetType().Name}";
            }

            step = "sample-private-bytes";
            var after = readPrivateBytes();
            var elapsedMs = Stopwatch.GetElapsedTime(started).Ticks / TimeSpan.TicksPerMillisecond;
            EmitLine(FormattableString.Invariant(
                $"{CompletedLinePrefix}private_bytes_before={before} private_bytes_after={after} elapsed_ms={elapsedMs}"));
            if (trimWarning is not null)
                EmitLine($"{WarningLinePrefix}step=trim-working-set {trimWarning}");
            return (before, after);
        }
        catch (Exception ex)
        {
            EmitLine($"{WarningLinePrefix}step={step} exception={ex.GetType().Name}");
            return null;
        }

        void EmitLine(string line)
        {
            try { emit(line); }
            catch (Exception) { /* Startup can continue when the output sink is unavailable. */ }
        }

        static long ReadPrivateBytes()
        {
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            return process.PrivateMemorySize64;
        }

        static string? TrimWorkingSet()
        {
            if (!OperatingSystem.IsWindows())
                return "error=unsupported";

            // Evict resident pages after the GC has decommitted unused heap memory.
            return Native.SetProcessWorkingSetSize(Native.GetCurrentProcess(), -1, -1)
                ? null
                : FormattableString.Invariant($"win32_error={Marshal.GetLastPInvokeError()}");
        }
    }

    private static class Native
    {
        [DllImport("kernel32.dll", ExactSpelling = true)]
        internal static extern nint GetCurrentProcess();

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetProcessWorkingSetSize(nint process, nint minimum, nint maximum);
    }
}
