using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed class CliInvocationPhases(Func<ulong?> readCounter)
{
    internal sealed record Phase(string Name, double WallElapsedMs, ulong BytesRead);

    private static readonly AsyncLocal<CliInvocationPhases?> Current = new();
    private readonly List<Phase?> _phases = [];

    internal static InvocationScope Begin(Func<ulong?>? readCounter = null) =>
        new(new CliInvocationPhases(readCounter ?? ReadProcessBytes));

    internal static T Measure<T>(string name, Func<T> load)
    {
        using var phase = Start(name);
        return load();
    }

    internal static IDisposable? Start(string name)
    {
        var collector = Current.Value;
        if (collector is null)
            return null;

        int index;
        lock (collector._phases)
        {
            index = collector._phases.Count;
            collector._phases.Add(null);
        }
        return new PhaseScope(collector, index, name);
    }

    private IReadOnlyList<Phase> Snapshot()
    {
        lock (_phases)
            return _phases.OfType<Phase>().ToArray();
    }

    private ulong? TryReadCounter()
    {
        try { return readCounter(); }
        catch { return null; }
    }

    private sealed class PhaseScope(CliInvocationPhases collector, int index, string name) : IDisposable
    {
        private readonly ulong? _startBytes = collector.TryReadCounter();
        private readonly long _startTime = Stopwatch.GetTimestamp();

        public void Dispose()
        {
            var elapsed = Stopwatch.GetElapsedTime(_startTime).TotalMilliseconds;
            var endBytes = collector.TryReadCounter();
            var bytesRead = _startBytes is ulong start && endBytes is ulong end && end >= start ? end - start : 0;
            lock (collector._phases)
                collector._phases[index] = new Phase(name, elapsed, bytesRead);
        }
    }

    internal sealed class InvocationScope : IDisposable
    {
        private readonly CliInvocationPhases? _previous = Current.Value;
        private readonly CliInvocationPhases _collector;

        internal InvocationScope(CliInvocationPhases collector)
        {
            _collector = collector;
            Current.Value = collector;
        }

        internal IReadOnlyList<Phase> Snapshot() => _collector.Snapshot();

        public void Dispose() => Current.Value = _previous;
    }

    private static ulong? ReadProcessBytes() =>
        OperatingSystem.IsWindows() && GetProcessIoCounters(GetCurrentProcess(), out var counters)
            ? counters.ReadTransferCount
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
