using System.Runtime.InteropServices;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>Records console code-page changes for one loop without changing console state.</summary>
internal sealed class ConductorConsoleCodePageWatch
{
    private readonly BoundedConsoleCodePageRead _read;
    private readonly bool _disabled;
    private (uint Input, uint Output)? _lastRecorded;

    internal ConductorConsoleCodePageWatch(Func<(uint Input, uint Output)?>? readCodePages = null)
        : this(new BoundedConsoleCodePageRead(readCodePages ?? ReadCodePages))
    {
    }

    internal ConductorConsoleCodePageWatch(
        Func<(uint Input, uint Output)?> readCodePages,
        TimeProvider timeProvider,
        Func<ManualResetEventSlim, TimeSpan, bool> waitForCompletion)
        : this(new BoundedConsoleCodePageRead(readCodePages, timeProvider, waitForCompletion))
    {
    }

    private ConductorConsoleCodePageWatch(BoundedConsoleCodePageRead read)
    {
        _read = read;
        // A completed startup read without a console disables the watch.
        _disabled = _read.TryRead(out _lastRecorded) && _lastRecorded is null;
    }

    internal IReadOnlyList<string> Observe()
    {
        if (_disabled || !_read.TryRead(out var reading) || reading is not { } after)
            return [];

        var previous = _lastRecorded;
        _lastRecorded = after;
        if (previous is not { } before || before == after)
            return [];

        return [$"CONSOLE_CODE_PAGE_CHANGED detail=\"input={before.Input}->{after.Input} output={before.Output}->{after.Output}\""];
    }

    private static (uint Input, uint Output)? ReadCodePages()
    {
        if (!OperatingSystem.IsWindows() || Windows.GetConsoleProcessList(new uint[1], 1) == 0)
            return null;
        return (Windows.GetConsoleCP(), Windows.GetConsoleOutputCP());
    }

    private static class Windows
    {
        [DllImport("kernel32.dll")]
        internal static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);

        [DllImport("kernel32.dll")]
        internal static extern uint GetConsoleCP();

        [DllImport("kernel32.dll")]
        internal static extern uint GetConsoleOutputCP();
    }
}
