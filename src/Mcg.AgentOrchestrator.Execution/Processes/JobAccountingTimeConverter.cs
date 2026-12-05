namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class JobAccountingTimeConverter
{
    internal static (long CpuMilliseconds, long KernelMilliseconds) Convert(long userTicks, long kernelTicks)
    {
        userTicks = Math.Max(0L, userTicks);
        kernelTicks = Math.Max(0L, kernelTicks);
        var totalTicks = long.MaxValue - userTicks < kernelTicks
            ? long.MaxValue
            : userTicks + kernelTicks;

        return (totalTicks / TimeSpan.TicksPerMillisecond, kernelTicks / TimeSpan.TicksPerMillisecond);
    }
}
