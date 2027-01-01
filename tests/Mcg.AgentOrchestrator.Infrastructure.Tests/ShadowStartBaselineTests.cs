using Mcg.AgentOrchestrator.Infrastructure;
using static ShadowStartGateStepTests;

public sealed class ShadowStartBaselineTests : IDisposable
{
    private readonly ShadowStartGateStepTests _candidate = new();
    public void Dispose() => _candidate.Dispose();

    [Theory]
    [InlineData("1500", true)]
    [InlineData("4000", true)]
    [InlineData("4001", false)]
    public async Task MaximumControlsBothWindowsRegardlessOfMedian(string tick, bool expected)
    {
        foreach (var middle in new[] { 1000, 3500 })
        {
            var baseline = new ShadowStartBaseline(_candidate.Root, $"repo-{middle}");
            foreach (var time in new[] { 500, middle, middle, middle, 4000 })
                await baseline.RecordAsync(new(time, 9000, 700, 2345), default);

            var check = await RunAsync(baseline, _candidate.Root, [], Report(tick));
            Assert.Equal(expected, check!.Passed);
            Assert.Null(check.FailureClassification);
            Assert.Equal(expected ? 6 : 5, baseline.Read().Length);
        }
    }

    [Theory]
    [InlineData(4000, "5", "65")]
    [InlineData(80001, "100.002", "160.002")]
    [InlineData(400000, "500", "600")]
    public async Task DerivedLimitsReachCommand(long maximum, string startup, string total)
    {
        var baseline = new ShadowStartBaseline(_candidate.Root, "repo");
        await baseline.RecordAsync(new(maximum, maximum, 1, 0), default);
        List<WorkerProcessDirectRunRequest> requests = [];
        var result = await RunAsync(baseline, _candidate.Root, requests, Report("1500"));
        Assert.True(result!.Passed);
        var request = Assert.Single(requests);
        var args = request.Arguments.ToList();
        Assert.Contains("--startup-ceiling-seconds", args);
        Assert.Contains("--budget-seconds", args);
        Assert.Equal(startup, args[args.IndexOf("--startup-ceiling-seconds") + 1]);
        Assert.Equal(total, args[args.IndexOf("--budget-seconds") + 1]);
        Assert.True(request.Timeout > TimeSpan.FromSeconds(double.Parse(startup, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task BootstrapBlocksAsApparatusAndSeedsOnlyAPass()
    {
        var baseline = new ShadowStartBaseline(_candidate.Root, "repo");
        List<WorkerProcessDirectRunRequest> requests = [];
        foreach (var report in new[] { Report("unavailable", "startup-ceiling"), Report("1234") })
        {
            var result = await RunAsync(baseline, _candidate.Root, requests, report);
            Assert.False(result!.Passed);
            Assert.False(result.Advisory);
            Assert.Equal("shadow-start-baseline-apparatus", result.FailureClassification);
            Assert.Contains("baseline=missing", result.ResultSummary);
            Assert.DoesNotContain("--startup-ceiling-seconds", requests[^1].Arguments);
            Assert.DoesNotContain("--budget-seconds", requests[^1].Arguments);
        }
        Assert.Equal(new ShadowStartBaseline.Sample(1234, 9000, 700, 2345), Assert.Single(baseline.Read()));
    }

    [Fact]
    public async Task ReopeningRetainsLast32AndIsolatesRepositories()
    {
        var baseline = new ShadowStartBaseline(_candidate.Root, "repo");
        for (var i = 33; i > 0; i--)
            await baseline.RecordAsync(new(i, 100, 1, 0), default);
        var reopened = new ShadowStartBaseline(_candidate.Root, "repo");
        Assert.Equal(32, reopened.Read().Length);
        Assert.Equal(32, reopened.ReadSnapshot()!.MaximumFirstTickMs);
        Assert.Null(new ShadowStartBaseline(_candidate.Root, "other").ReadSnapshot());
        Assert.Throws<OverflowException>(() => new ShadowStartBaseline.Snapshot(long.MaxValue).LaunchLimits());
    }

    [Fact]
    public async Task BrokenControlBlocksWithoutOverwrite()
    {
        var baseline = new ShadowStartBaseline(_candidate.Root, "repo");
        await baseline.RecordAsync(new(10, 100, 1, 0), default);
        var file = Assert.Single(Directory.GetFiles(_candidate.Root, "*.json", SearchOption.AllDirectories));
        File.WriteAllText(file, "{}");
        List<WorkerProcessDirectRunRequest> requests = [];
        var result = await RunAsync(baseline, _candidate.Root, requests, Report("1"));
        Assert.Equal("shadow-start-baseline-apparatus", result!.FailureClassification);
        Assert.Empty(requests);
        Assert.Equal("{}", File.ReadAllText(file));
    }
}
