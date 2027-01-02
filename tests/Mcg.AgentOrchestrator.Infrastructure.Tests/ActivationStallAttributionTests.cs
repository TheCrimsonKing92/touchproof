using Mcg.AgentOrchestrator.App.Orchestration;

public sealed class ActivationStallAttributionTests
{
    private static ActivationStallAttribution.Tick Incident(int ms, bool reverse = false)
    {
        var ids = Enumerable.Range(1, 13).Select(i => i.ToString("x8")).ToArray();
        if (reverse) Array.Reverse(ids);
        return new(1, ids, new() { ["sweep"] = 150, ["per-goal-walk"] = ms },
            new(1, ms, 13, "00000001:317000ms:held", "walk-dispatch-candidate-holds:2:152000:1"));
    }

    [Fact]
    public void JanuaryBoardReproducesWalkOnRetainedBuild()
    {
        // Synthetic measured phases for the 13-goal, 600s silence scenario.
        var stalled = Incident(700000);
        var result = ActivationStallAttribution.Classify(stalled, Incident(594853, reverse: true));
        Assert.True(result.StateDriven);
        foreach (var goal in stalled.Goals) Assert.Contains(goal, result.Evidence);
        Assert.Contains("dominant=per-goal-walk", result.Evidence);
        Assert.Contains("elapsed_ms=700000", result.Evidence);
        Assert.Contains("elapsed_ms=594853", result.Evidence);
        Assert.Contains("ratio=1.17", result.Evidence);
        Assert.Contains("tolerance=1.25", result.Evidence);
    }

    [Fact]
    public void FastRetainedTickImplicatesSuccessor()
    {
        var result = ActivationStallAttribution.Classify(Incident(700000), Incident(250));
        Assert.False(result.StateDriven);
        Assert.Contains("elapsed_ms=250", result.Evidence);
        Assert.Contains("elapsed_ms=700000", result.Evidence);
    }

    [Fact]
    public void MissingRetainedTimingsImplicateSuccessor()
    {
        var result = ActivationStallAttribution.Classify(Incident(700000), null);
        Assert.False(result.StateDriven);
        Assert.Contains("restored=unavailable", result.Evidence);
    }

    [Fact]
    public void InclusiveSymmetricBoundaryRequiresCompleteMatchingCohortAndPhase()
    {
        var a = Incident(500);
        var b = Incident(400);
        Assert.True(ActivationStallAttribution.Classify(b, a).StateDriven);
        Assert.False(ActivationStallAttribution.Classify(a, Incident(399)).StateDriven);
        b.Phases["sweep"] = 501;
        Assert.False(ActivationStallAttribution.Classify(a, b).StateDriven);
        b.Phases["sweep"] = 150;
        b.Goals[12] = "deadbeef";
        Assert.False(ActivationStallAttribution.Classify(a, b).StateDriven);
        Assert.False(ActivationStallAttribution.Classify(a, a with { Goals = [a.Goals[0]] }).StateDriven);
    }

    [Fact]
    public void CollectorKeepsLatestCompleteTickSeparateFromFirstAndPartialTicks()
    {
        var collector = new ActivationStallAttribution.Collector();
        for (var tick = 1; tick <= 3; tick++)
        {
            collector.Observe($"PHASE_TIMING tick={tick} phase=sweep elapsed_ms=10");
            collector.Observe($"PHASE_TIMING tick={tick} phase=dispatch goal=12345678 elapsed_ms=900000");
            collector.Observe($"PHASE_TIMING tick={tick} phase=per-goal-walk elapsed_ms=600 goals=1");
            collector.Observe("GOAL goal=12345678 result=held");
            collector.Observe($"TICK_END tick={tick} advanced=0 held=1 escalated=0 done=0 ts=2027-01-01T00:00:00Z");
            Assert.Equal(tick - 1, collector.Latest?.Number ?? 0);
            if (tick < 3) collector.Observe($"TICK_END tick={tick} activation=true ts=2027-01-01T00:00:01Z");
            collector.Observe($"PHASE_TIMING tick={tick} phase=worktree-scan elapsed_ms=900000");
        }
        Assert.Equal(1, collector.First?.Number);
        Assert.Equal(2, collector.Latest?.Number);
        Assert.False(ActivationStallAttribution.Classify(collector.Latest, collector.First).StateDriven);
        Assert.DoesNotContain("dispatch", collector.Latest!.Phases.Keys);
    }

    [Fact]
    public void ReadsGoalWalkWithNestedStepsAndTimestamp()
    {
        const string line = "PHASE_TIMING tick=1 phase=per-goal-walk elapsed_ms=594853 goals=13 " +
            "slowest=00000001:317000ms:held walk_steps=walk-policy:1:30:1 ts=2027-01-01T00:00:00Z";
        Assert.Equal(new TickStepLedgerReader.GoalWalk(1, 594853, 13, "00000001:317000ms:held",
            "walk-policy:1:30:1"), TickStepLedgerReader.ReadGoalWalk(line));
        Assert.Null(TickStepLedgerReader.ReadGoalWalk(line.Replace("594853", "NaN", StringComparison.Ordinal)));
    }
}
