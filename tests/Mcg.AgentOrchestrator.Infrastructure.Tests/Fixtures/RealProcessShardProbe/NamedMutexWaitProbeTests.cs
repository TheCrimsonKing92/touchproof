using System.Runtime.CompilerServices;

public sealed class NamedMutexWaitProbeTests
{
    [Xunit.Fact]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void BlocksOnHelperHeldMutex()
    {
        var name = Environment.GetEnvironmentVariable("MCG_STACK_PROBE_MUTEX");
        if (!OperatingSystem.IsWindows() || name is null) return;

        using var mutex = Mutex.OpenExisting(name);
        using var waiting = EventWaitHandle.OpenExisting(name + "-waiting");
        WaitHandle.SignalAndWait(waiting, mutex);
        mutex.ReleaseMutex();
    }
}
