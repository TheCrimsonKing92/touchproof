using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AcceptanceLaneStackReportTests
{
    [Fact]
    public void KeepsTestMethodAndWaitFrameWithAccurateCountsAndBoundedOutput()
    {
        var input = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"""
            Thread (0x{i:x}):
              [Native Frames]
              System.Private.CoreLib!System.Threading.WaitHandle.WaitOneNoCheck(int)
            {string.Join('\n', Enumerable.Repeat("  Probe!Probe.Helper." + new string('界', 500) + "()", 20))}
              Probe!Probe.Scenarios+<WaitAsync>d__6.MoveNext()
              System.Private.CoreLib!System.Reflection.MethodBaseInvoker.InvokeWithNoArgs()
              xunit.v3.core!Xunit.v3.TestRunner.InvokeTest()
            """)) + "\nThread (0xff):\n  Probe!Probe.Program.Main()\n";
        var report = AcceptanceLaneStackReport.Parse(new(42, DateTimeOffset.UnixEpoch, "pending"), input,
            incomplete: false, AcceptanceLaneStackReport.LaneThreadLimit, CancellationToken.None);
        Assert.Equal(41, report.ManagedThreadCount);
        Assert.Equal(40, report.TestThreadCount);
        Assert.Equal(32, report.DisplayedThreadCount);
        Assert.All(report.Threads!, thread =>
        {
            Assert.Equal("Probe.Scenarios.WaitAsync", thread.TestMethod);
            Assert.Equal(16, thread.Frames.Count);
            Assert.True(thread.Truncated);
            Assert.Contains(thread.Frames, frame => frame.Contains("WaitHandle.WaitOneNoCheck", StringComparison.Ordinal));
        });

        var bounded = AcceptanceLaneStackReport.BoundRecord(new(null, [report]));
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(bounded).Length <= 64 * 1024);
        Assert.True(bounded.Truncated);
        var process = Assert.Single(bounded.Processes);
        Assert.Equal(41, process.ManagedThreadCount);
        Assert.Equal(40, process.TestThreadCount);
        Assert.InRange(process.DisplayedThreadCount, 1, 31);
    }

    [Fact]
    public void TruncatedInputNeverPublishesSampledCounts()
    {
        const string input = """
            Thread (0x1):
              Probe!Probe.Waits()
              xunit.v3.core!Xunit.v3.TestRunner.InvokeTest()
            Thread (0x2):
              Probe!Probe.OtherTest(
            """;
        var report = AcceptanceLaneStackReport.Parse(new(42, DateTimeOffset.UnixEpoch, "pending"), input,
            incomplete: true, AcceptanceLaneStackReport.LaneThreadLimit, CancellationToken.None);
        Assert.Null(report.ManagedThreadCount);
        Assert.Null(report.TestThreadCount);
        Assert.True(report.Truncated);
        Assert.Equal("Probe.Waits", Assert.Single(report.Threads!).TestMethod);
    }
}
