using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class JobAccountingTimeConverterTests
{
    [Fact]
    public void ConvertSeparatesKernelFromTotal()
    {
        var times = JobAccountingTimeConverter.Convert(30_000, 20_000);

        Assert.Equal(5, times.CpuMilliseconds);
        Assert.Equal(2, times.KernelMilliseconds);
    }

    [Fact]
    public void ConvertRoundsTotalFromTickSum()
    {
        var times = JobAccountingTimeConverter.Convert(15_000, 15_000);

        Assert.Equal(3, times.CpuMilliseconds);
        Assert.Equal(1, times.KernelMilliseconds);
    }

    [Fact]
    public void EmptyDefaultsKernelToZero()
    {
        Assert.Equal(0, WorkerProcessJobAccounting.Empty.KernelMilliseconds);
    }

    [Theory]
    [InlineData(-1L, 10_000L, 1L, 1L)]
    [InlineData(10_000L, -1L, 1L, 0L)]
    [InlineData(long.MinValue, -1L, 0L, 0L)]
    [InlineData(long.MaxValue, long.MaxValue,
        long.MaxValue / TimeSpan.TicksPerMillisecond, long.MaxValue / TimeSpan.TicksPerMillisecond)]
    public void ConvertClampsNegativeTicksAndSaturatesOverflow(
        long userTicks,
        long kernelTicks,
        long expectedCpu,
        long expectedKernel)
    {
        var times = JobAccountingTimeConverter.Convert(userTicks, kernelTicks);

        Assert.Equal(expectedCpu, times.CpuMilliseconds);
        Assert.Equal(expectedKernel, times.KernelMilliseconds);
    }
}
