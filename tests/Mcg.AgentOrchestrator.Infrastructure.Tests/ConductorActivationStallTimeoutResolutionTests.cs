using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: pure resolution of a configured value; no environment, clock, file or process.
// 2026-10-16 20:14Z and 20:18Z: a full board's first tick ran past the old fixed 2-minute activation stall
// timeout, so both the new build and the restored build were reverted (ACTIVATION_FAILED_BOTH, TickStall).
public sealed class ConductorActivationStallTimeoutResolutionTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-number")]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("100000")]
    public void MissingOrInvalidSetting_UsesTheTenMinuteDefault(string? configured) =>
        Assert.Equal(TimeSpan.FromMinutes(10), ConductorContinuitySupervisor.ResolveActivationStallTimeout(configured));

    [Theory]
    [InlineData("2", 2)]
    [InlineData("4.5", 4.5)]
    [InlineData("30", 30)]
    public void PositiveMinutes_AreHonoured(string configured, double minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), ConductorContinuitySupervisor.ResolveActivationStallTimeout(configured));

    [Fact]
    public void DefaultExceedsTheSlowestFirstTickMeasuredOnTheIncidentDay() =>
        Assert.True(ConductorContinuitySupervisor.DefaultActivationStallTimeout > TimeSpan.FromMinutes(4));

    [Fact]
    public void ContinuousOutputStillExpiresAtTheResolvedDefaultTickStallBudget()
    {
        var start = DateTimeOffset.UnixEpoch;
        var silence = ConductorContinuitySupervisor.ResolveActivationStallTimeout(null);
        var ceiling = ConductorContinuitySupervisor.ResolveTickStallBudget(null);
        var deadline = new ConductorFirstTickProgressDeadline(start, silence, ceiling);
        Assert.Equal(TimeSpan.FromMinutes(10), deadline.Evaluate(start).Delay);

        for (var elapsed = TimeSpan.FromMinutes(5); elapsed < ceiling; elapsed += TimeSpan.FromMinutes(5))
            deadline.Observe(start + elapsed);

        var atCeiling = deadline.Evaluate(start + ceiling);
        Assert.Equal(TimeSpan.Zero, atCeiling.Delay);
        Assert.Equal(ConductorFirstTickProgressDeadline.Limit.Ceiling, atCeiling.Expired);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(5, 2)]
    public void CeilingWinsWhenItIsEarlierThanOrTiedWithSilence(int silenceMinutes, int ceilingMinutes)
    {
        var start = DateTimeOffset.UnixEpoch;
        var ceiling = TimeSpan.FromMinutes(ceilingMinutes);
        var deadline = new ConductorFirstTickProgressDeadline(start, TimeSpan.FromMinutes(silenceMinutes), ceiling);

        var before = deadline.Evaluate(start + ceiling - TimeSpan.FromTicks(1));
        Assert.Equal(TimeSpan.FromTicks(1), before.Delay);
        Assert.Equal(ConductorFirstTickProgressDeadline.Limit.Ceiling, before.Armed);
        Assert.Equal(ConductorFirstTickProgressDeadline.Limit.None, before.Expired);
        Assert.Equal(ConductorFirstTickProgressDeadline.Limit.Ceiling, deadline.Evaluate(start + ceiling).Expired);
    }

    [Fact]
    public void LateOutputCannotEraseTheEarlierSilenceExpiry()
    {
        var start = DateTimeOffset.UnixEpoch;
        var deadline = new ConductorFirstTickProgressDeadline(start, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4));

        deadline.Observe(start.AddMinutes(2));
        deadline.Observe(start.AddMinutes(5));

        Assert.Equal(ConductorFirstTickProgressDeadline.Limit.Silence, deadline.Evaluate(start.AddMinutes(5)).Expired);
    }
}
