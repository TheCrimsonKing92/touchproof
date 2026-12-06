using Mcg.AgentOrchestrator.Core;
using Xunit;

public sealed class DriverContextPerCallSummaryTests
{
    [Fact]
    public void Create_CountsOnlyCallsStrictlyAboveTarget()
    {
        var summary = DriverContextPerCallSummary.Create(
        [
            Segment(new(10000, 450000, 40000, null, null)),
            Segment(new(10000, 250000, 40000, 1000000, null)),
            Segment(new(10000, 350000, 40000, 1000000, null))
        ], 400000);

        Assert.Equal(3, summary.Calls);
        Assert.Equal(400000m, summary.Median);
        Assert.Equal(500000m, summary.Maximum);
        Assert.Equal(400000, summary.Target);
        Assert.Equal(1, summary.AboveTarget);
        Assert.Equal(0, summary.UnknownSegments);
    }

    [Fact]
    public void Create_PreservesLargeSumsAndHalfTokenMedian()
    {
        var summary = DriverContextPerCallSummary.Create(
        [
            Segment(new(long.MaxValue, long.MaxValue, long.MaxValue, null, null)),
            Segment(new(long.MaxValue, long.MaxValue, long.MaxValue - 1, null, null))
        ], long.MaxValue);

        const decimal largestContext = 3m * long.MaxValue;
        Assert.Equal(largestContext - 0.5m, summary.Median);
        Assert.Equal(largestContext, summary.Maximum);
        Assert.Equal(2, summary.AboveTarget);
    }

    [Theory]
    [InlineData(null, 1L, 1L)]
    [InlineData(1L, null, 1L)]
    [InlineData(1L, 1L, null)]
    [InlineData(-1L, 1L, 1L)]
    public void Create_ExcludesSegmentsWithUnknownContextFields(long? input, long? reads, long? writes)
    {
        var unknown = Segment(new(input, reads, writes, 5, null));
        var zero = Segment(new(0, 0, 0, null, null));
        var summary = DriverContextPerCallSummary.Create([unknown, zero], 1);

        Assert.Equal(1, summary.Calls);
        Assert.Equal(0m, summary.Median);
        Assert.Equal(0m, summary.Maximum);
        Assert.Equal(0, summary.AboveTarget);
        Assert.Equal(1, summary.UnknownSegments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Create_ReportsUnknownFiguresWhenNoCallsQualify(bool hasUnknownSegment)
    {
        DriverUsageSegment[] segments = hasUnknownSegment ? [Segment(new(null, null, null, 5, null))] : [];
        var summary = DriverContextPerCallSummary.Create(segments, 1);

        Assert.Equal(0, summary.Calls);
        Assert.Null(summary.Median);
        Assert.Null(summary.Maximum);
        Assert.Null(summary.AboveTarget);
        Assert.Equal(hasUnknownSegment ? 1 : 0, summary.UnknownSegments);
    }

    private static DriverUsageSegment Segment(DriverTokenCounts counts)
    {
        var start = DateTimeOffset.UnixEpoch;
        return new("alias", new(start, start.AddSeconds(1)), TimeSpan.FromSeconds(1), counts);
    }
}
