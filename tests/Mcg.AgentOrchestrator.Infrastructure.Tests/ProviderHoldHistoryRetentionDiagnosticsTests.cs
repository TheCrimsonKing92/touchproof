using System.Globalization;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: all seed inputs, startup diagnostics and heartbeat state are private.
public sealed class ProviderHoldHistoryRetentionDiagnosticsTests
{
    [Fact]
    public void StartupCompletionReportsRetainedRecordCountAndEstimatedBytes()
    {
        var kernel = new AgentOrchestratorKernel();
        var repository = new ProviderHoldHistoryRetentionReachabilityTests.SeedRepository(goalCount: 2);
        var lines = new List<string>();
        var heartbeat = new ConductorStartupHeartbeat(_ => { }, () => ProviderHoldHistoryRetentionReachabilityTests.Start,
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));

        ProviderHoldHistoryStartupSeed.ApplyRequired(kernel, repository, lines.Add, heartbeat);

        const string prefix = "STARTUP_COMPLETE phase=provider-hold-history-seed ";
        var line = Assert.Single(lines, line => line.StartsWith(prefix, StringComparison.Ordinal));
        var fields = line[prefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(field => field.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);

        Assert.Equal(2, kernel.ProviderHoldHistory.Retained.Count);
        Assert.Equal(2, int.Parse(fields["retained_records"], CultureInfo.InvariantCulture));
        var estimate = long.Parse(fields["retained_estimated_bytes"], CultureInfo.InvariantCulture);
        Assert.True(estimate > 0);
        Assert.Equal(kernel.ProviderHoldHistory.EstimateRetainedBytes(), estimate);
    }
}
