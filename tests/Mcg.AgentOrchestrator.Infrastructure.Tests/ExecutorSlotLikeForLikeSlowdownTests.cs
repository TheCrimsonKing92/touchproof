using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using static ExecutorSlotTestData;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

// Parallel-safe: each dispatch has its own ledger, clock and fake executor.
public sealed class ExecutorSlotLikeForLikeSlowdownTests
{
    [Theory]
    [InlineData(false, true, 75d)]
    [InlineData(true, true, null)]
    [InlineData(null, true, 120d)]
    [InlineData(null, false, null)]
    [InlineData(true, false, null)]
    public async Task Dispatch_RecordsPredictionAndAttributesOnlyGateRows(bool? fallback, bool packed, double? expected)
    {
        using var fixture = new ExecutorSlotControllerFixture();
        var clock = new ManualRemoteLaneClock();
        var now = clock.GetUtcNow();
        var executor = new FakeRemoteLaneExecutor();
        var entry = new RemoteLaneExecutorEntry("exec", 60, RunnerAlias: "runner-host");
        var check = new Check
        {
            Name = "infrastructure tests: Selected", Type = "dotnet-test",
            Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
            Arguments = ["--filter", "FullyQualifiedName~SelectedTests"],
            SelectedCosts = fallback is null ? null : new(new Dictionary<string, double> { ["A"] = 30, ["B"] = 45 },
                FallbackClasses: fallback.Value ? new HashSet<string> { "B" } : null),
            EstimatedSerialSeconds = 120, PackerWallSeconds = packed ? 90 : null
        };
        using var coordinator = new RemoteLaneCoordinator(new([entry], [check.Name], null),
            new RemoteLaneCandidateIdentity("gate", "goal", "commit", "tree", "main", "manifest"),
            fixture.Root, null, executor, clock, TimeSpan.FromMilliseconds(1), null);
        Assert.True(coordinator.IsEligible(check));
        Assert.Equal(entry, coordinator.TryClaimIdleExecutor());
        var timeout = TimeSpan.FromMinutes(40);
        await coordinator.RunRemoteAsync(check, entry, timeout, timeout, CancellationToken.None);
        Assert.Equal(expected, Assert.Single(executor.Requests).PlannedSeconds);
        var path = RemoteExecutorHealthLedger.ResolveStorePath(fixture.Root);
        Assert.Equal(expected, Assert.Single(RemoteExecutorHealthLedger.ReadAll(path)).PlannedSeconds);
        using var json = JsonDocument.Parse(Assert.Single(File.ReadAllLines(path)));
        Assert.Equal(expected.HasValue, json.RootElement.TryGetProperty("planned_seconds", out var prediction));
        if (expected.HasValue) Assert.Equal(expected.Value, prediction.GetDouble());

        var binding = new RemoteLaneBinding("exec", "other", "commit", "tree", "main", "filter", "manifest");
        RemoteExecutorHealthLedger.Append(path, new(now, "exec", "focused", "other", RemoteLaneOutcomeCode.Accepted,
            null, binding, binding, GoalId: "goal", RemoteDurationSeconds: 10, PlannedSeconds: 999));
        File.AppendAllText(path, $$$$"""
            {"observed_at":"{{{{now:O}}}}","executor_id":"exec","gate_attempt_id":"gate","lane":"legacy","outcome":"accepted","attempt":{"last_status":{"seconds":10}}}
            """ + Environment.NewLine);
        var samples = ExecutorSlotSampleReader.Read(path, "exec", now.AddHours(-1), now);
        Assert.Equal(expected, samples.Single(s => s.Lane == check.Name).PlannedSeconds);
        Assert.Null(samples.Single(s => s.Lane == "focused-evidence").PlannedSeconds);
        Assert.Null(samples.Single(s => s.Lane == "legacy").PlannedSeconds);
    }

    [Fact]
    public void JobMix_ProportionalWindowsStayStable()
    {
        var settings = Settings with { StableWindows = 3 };
        var first = Jobs(lane: "reference", planned: 10).Concat(Jobs(2, 10, lane: "small", prefix: "s",
            end: Now.AddSeconds(-30), planned: 10)).ToArray();
        var before = ExecutorSlotDecision.Decide(first, settings, null, 2, false, Now);
        var second = Jobs(2, 100, lane: "large", prefix: "l", end: Now.AddSeconds(-10), planned: 100);
        var after = ExecutorSlotDecision.Decide([.. first, .. second], settings, before.NextState, 2, false, Now);
        Assert.InRange(Math.Abs(before.Estimates[1].Slowdown!.Value - 1), 0, 1e-9);
        Assert.InRange(Math.Abs(after.ComparisonTrial!.Slowdown!.Value - 1), 0, 1e-9);
        Assert.Equal("hold", after.UnderlyingAction);
        Assert.Equal("accumulating-stable-windows", after.Reason);
        Assert.Equal(2, after.NextState.StableWindows);
        Assert.Null(after.NextState.Trial);
    }

    [Fact]
    public void Concurrency_SameJobsRunSlower()
    {
        var solo = Jobs(count: 2, lane: "small", planned: 10)
            .Concat(Jobs(1, 60, count: 2, lane: "large", prefix: "large", planned: 60)).ToArray();
        var concurrent = solo.Select(s => s with { Concurrency = 2, RemoteSeconds = s.RemoteSeconds * 1.5 }).ToArray();
        var estimate = ExecutorSlotDecision.Estimate(concurrent, solo, 2, Settings);
        Assert.True(estimate.Slowdown > 1);
        Assert.Equal(1.5, estimate.Slowdown!.Value, 9);
        Assert.Equal(2 / 1.5, estimate.Throughput!.Value, 9);
    }

    [Fact]
    public void SparseLanes_ShareSoloBaseline()
    {
        var settings = new ExecutorSlotControllerSettings();
        var solo = Jobs(count: settings.MinimumSoloSamples, planned: 5)
            .Select(s => s with { Lane = s.AttemptId }).ToArray();
        var estimate = ExecutorSlotDecision.Estimate(solo, solo, 1, settings);
        var pool = Assert.Single(estimate.Lanes, l => l.Exclusion is null);
        Assert.Equal(settings.MinimumSoloSamples, pool.SoloSamples);
        Assert.Equal(2d, pool.SoloMedianSeconds);
        Assert.Equal(1d, estimate.Throughput);
    }

    [Theory]
    [InlineData(null, "missing-planned-seconds")]
    [InlineData(double.NaN, "invalid-planned-seconds")]
    [InlineData(double.PositiveInfinity, "invalid-planned-seconds")]
    [InlineData(0d, "invalid-planned-seconds")]
    [InlineData(-1d, "invalid-planned-seconds")]
    public void BadPrediction_ExcludedFromBothMedians(double? planned, string reason)
    {
        var solo = Jobs(planned: 5);
        var concurrent = Jobs(2, 15, planned: 5);
        var badSolo = Jobs(1, 500, prefix: "badSolo", planned: planned);
        var badConcurrent = Jobs(2, 1, prefix: "badConcurrent", planned: planned);
        var estimate = ExecutorSlotDecision.Estimate([.. concurrent, .. badConcurrent], [.. solo, .. badSolo], 2, Settings);
        var excluded = Assert.Single(estimate.Lanes, l => l.Exclusion == reason);
        Assert.Equal(badConcurrent.Length, excluded.Jobs);
        Assert.Equal(badSolo.Length, excluded.SoloSamples);
        var pair = ExecutorSlotDecision.Compare(estimate, estimate);
        Assert.Contains(pair.Baseline.Lanes, l => l.Exclusion == reason && l.Weight == 0);
        Assert.Contains(pair.Trial.Lanes, l => l.Exclusion == reason && l.Weight == 0);
        var pool = Assert.Single(estimate.Lanes, l => l.Exclusion is null);
        Assert.Equal(solo.Length, pool.SoloSamples);
        Assert.Equal(concurrent.Length, pool.Samples);
        Assert.Equal(2d, pool.SoloMedianSeconds);
        Assert.Equal(3d, pool.MedianSeconds);
        Assert.Equal(1.5, estimate.Slowdown);
        Assert.Null(ExecutorSlotDecision.Estimate(badConcurrent, badSolo, 2, Settings).Throughput);
    }
}
