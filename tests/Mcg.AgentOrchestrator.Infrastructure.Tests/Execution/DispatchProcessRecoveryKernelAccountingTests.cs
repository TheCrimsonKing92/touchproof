using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class DispatchProcessRecoveryKernelAccountingTests
{
    [Theory]
    [InlineData(3L, 4L, 7L)]
    [InlineData(long.MaxValue - 1, 4L, long.MaxValue)]
    public void FoldReleasedAccountingSumsKnownKernelValues(long first, long second, long expected)
    {
        var accounting = DispatchProcessRecoveryService.FoldReleasedAccounting(
        [
            new WorkerProcessJobAccounting(first, 0, 0, KernelMilliseconds: first),
            new WorkerProcessJobAccounting(second, 0, 0, KernelMilliseconds: second)
        ]);

        Assert.NotNull(accounting);
        Assert.Equal(expected, accounting.KernelMilliseconds);
    }

    [Fact]
    public void FoldReleasedAccountingKeepsKernelUnknownAfterEmptyInput()
    {
        var accounting = DispatchProcessRecoveryService.FoldReleasedAccounting(
        [
            new WorkerProcessJobAccounting(5, 0, 0, KernelMilliseconds: 2),
            WorkerProcessJobAccounting.Empty,
            new WorkerProcessJobAccounting(8, 0, 0, KernelMilliseconds: 3)
        ]);

        Assert.NotNull(accounting);
        Assert.Equal(13, accounting.CpuMilliseconds);
        Assert.Null(accounting.KernelMilliseconds);
    }

    [Fact]
    public void FoldReleasedAccountingReturnsNullWithoutRecords()
    {
        Assert.Null(DispatchProcessRecoveryService.FoldReleasedAccounting([]));
    }

    [Fact]
    public void MergeResourceAccountingKeepsMaximumKnownKernelValue()
    {
        var left = new TaskProcessResourceAccounting(20, 0, 0, KernelMilliseconds: 3);
        var right = new TaskProcessResourceAccounting(10, 0, 0, KernelMilliseconds: 7);

        var accounting = DispatchProcessRecoveryService.MergeResourceAccounting(left, right);

        Assert.NotNull(accounting);
        Assert.Equal(20, accounting.CpuMilliseconds);
        Assert.Equal(7, accounting.KernelMilliseconds);
    }

    [Fact]
    public void MergeResourceAccountingReturnsUnknownKernelWhenEitherRecordIsUnknown()
    {
        var known = new TaskProcessResourceAccounting(10, 0, 0, KernelMilliseconds: 7);
        var unknown = new TaskProcessResourceAccounting(20, 0, 0);

        var knownFirst = DispatchProcessRecoveryService.MergeResourceAccounting(known, unknown);
        var unknownFirst = DispatchProcessRecoveryService.MergeResourceAccounting(unknown, known);

        Assert.NotNull(knownFirst);
        Assert.NotNull(unknownFirst);
        Assert.Null(knownFirst.KernelMilliseconds);
        Assert.Null(unknownFirst.KernelMilliseconds);
    }

    [Fact]
    public void ProjectReapedAccountingDistinguishesEmptyFromReadRecords()
    {
        var empty = DispatchProcessRecoveryService.ProjectReapedAccounting(WorkerProcessJobAccounting.Empty);
        var read = DispatchProcessRecoveryService.ProjectReapedAccounting(
            new WorkerProcessJobAccounting(5, 0, 0, KernelMilliseconds: 3));
        var zeroTimeRead = DispatchProcessRecoveryService.ProjectReapedAccounting(
            new WorkerProcessJobAccounting(0, 0, 0, KernelMilliseconds: 0));

        Assert.Null(empty.KernelMilliseconds);
        Assert.Equal(3, read.KernelMilliseconds);
        Assert.Equal(0, zeroTimeRead.KernelMilliseconds);
    }
}
