using Mcg.AgentOrchestrator.App.Orchestration;

public sealed class ConductorJudgePanelSuspensionTests
{
    [Theory]
    [InlineData("EmptyOutput")]
    [InlineData("InvalidOutput")]
    [InlineData("InvocationFailed")]
    public async Task Two_protocol_failures_suspend_only_that_judge(string fault)
    {
        using var h = new PanelTestHarness();
        h.Sol.Fault = Enum.Parse<PanelJudgeOutcome>(fault);
        h.Enqueue("one");
        await h.Complete();
        Assert.Equal(PanelJudgeHealthState.Active, h.Store.Health("sol").State);
        var second = h.Enqueue("two");
        await h.Complete();
        var health = h.Store.Health("sol");
        Assert.Equal(PanelJudgeHealthState.Suspended, health.State);
        Assert.Equal(2, health.ConsecutiveFailures);
        Assert.Equal(second.Id, health.SuspendedCaseId);
        var third = h.Enqueue("three");
        await h.Complete();
        var skipped = h.Store.Results(third.Id).Single(result => result.Judge == "sol");
        Assert.Equal(PanelJudgeOutcome.Skipped, skipped.Outcome);
        Assert.Equal("judge-suspended", skipped.Reason);
        Assert.Equal(2, h.Sol.Calls);
        Assert.Equal(3, h.Sonnet.Calls);
        Assert.Equal(PanelJudgeOutcome.Valid, h.Store.Results(third.Id).Single(result => result.Judge == "sonnet").Outcome);
        Assert.Equal(PanelCaseTerminal.Completed, h.Store.Get(third.Id)!.Terminal);
        Assert.Equal(PanelJudgmentOutcome.Partial, h.Store.Judgment(third.Id).Outcome);
        Assert.Contains("judge-suspended", h.Store.Get(third.Id)!.Reason);
    }

    [Fact]
    public async Task Valid_output_resets_failures_and_timeouts_do_not_suspend()
    {
        using var h = new PanelTestHarness();
        h.Sol.Fault = PanelJudgeOutcome.EmptyOutput;
        h.Enqueue("one"); await h.Complete();
        h.Sol.Fault = null;
        h.Enqueue("two"); await h.Complete();
        Assert.Equal(0, h.Store.Health("sol").ConsecutiveFailures);
        h.Sol.Fault = PanelJudgeOutcome.TimedOut;
        h.Enqueue("three"); await h.Complete();
        h.Enqueue("four"); await h.Complete();
        Assert.Equal(PanelJudgeHealthState.Active, h.Store.Health("sol").State);
    }

    [Fact]
    public async Task Both_suspended_judges_produce_suspended_skip_without_calls()
    {
        using var h = new PanelTestHarness();
        h.Sol.Fault = h.Sonnet.Fault = PanelJudgeOutcome.EmptyOutput;
        h.Enqueue("one"); await h.Complete();
        h.Enqueue("two"); await h.Complete();
        var third = h.Enqueue("three"); await h.Complete();
        Assert.Equal(PanelCaseTerminal.SuspendedSkip, h.Store.Get(third.Id)!.Terminal);
        Assert.All(h.Store.Results(third.Id), result => Assert.Equal("judge-suspended", result.Reason));
        Assert.Equal(2, h.Sol.Calls);
        Assert.Equal(2, h.Sonnet.Calls);
    }

    [Fact]
    public async Task Cooldown_skips_until_the_host_clock_reaches_the_probe_deadline()
    {
        using var h = new PanelTestHarness();
        var suspended = await SuspendSol(h);
        Assert.Equal(PanelJudgeHealthState.Suspended, suspended.State);
        Assert.Equal(2, suspended.ConsecutiveFailures);
        Assert.Equal(h.Time.UtcNow, suspended.SuspendedAt);
        Assert.Equal(1, suspended.SuspensionCount);
        Assert.Equal(2, h.Sol.Calls);

        var deadline = h.Time.UtcNow.AddMinutes(30);
        h.Time.UtcNow = deadline.AddTicks(-1);
        var skipped = h.Enqueue("inside-cooldown");
        await h.Complete();
        var result = SolResult(h, skipped);
        Assert.Equal(PanelJudgeOutcome.Skipped, result.Outcome);
        Assert.Equal("judge-suspended", result.Reason);
        Assert.Equal(2, h.Sol.Calls);

        h.Time.UtcNow = deadline;
        var probe = h.Enqueue("at-deadline");
        await h.Complete();
        Assert.Equal(PanelJudgeOutcome.InvocationFailed, SolResult(h, probe).Outcome);
        Assert.Equal(3, h.Sol.Calls);
    }

    [Fact]
    public async Task Valid_probe_restores_active_and_the_following_case_launches_normally()
    {
        using var h = new PanelTestHarness();
        await SuspendSol(h);
        h.Time.UtcNow = h.Time.UtcNow.AddMinutes(30);
        h.Sol.Fault = null;
        var probe = h.Enqueue("recovery-probe");
        await h.Complete();

        Assert.Equal(3, h.Sol.Calls);
        Assert.Equal(PanelJudgeOutcome.Valid, SolResult(h, probe).Outcome);
        var health = h.Store.Health("sol");
        Assert.Equal(PanelJudgeHealthState.Active, health.State);
        Assert.Equal(0, health.ConsecutiveFailures);
        Assert.Null(health.SuspendedAt);
        Assert.Null(health.SuspendedCaseId);
        Assert.Equal(1, health.SuspensionCount);

        var normal = h.Enqueue("after-recovery");
        await h.Complete();
        Assert.Equal(4, h.Sol.Calls);
        Assert.Equal(PanelJudgeOutcome.Valid, SolResult(h, normal).Outcome);
    }

    [Fact]
    public async Task Failed_probes_double_cooldowns_and_keep_them_at_the_cap()
    {
        using var h = new PanelTestHarness();
        var health = await SuspendSol(h);
        h.Sol.Fault = PanelJudgeOutcome.TimedOut;

        int[] cooldowns = [30, 60, 120, 240, 240];
        for (var index = 0; index < cooldowns.Length; index++)
        {
            var deadline = h.Time.UtcNow.AddMinutes(cooldowns[index]);
            Assert.Equal(deadline, health.NextProbeAt);
            h.Time.UtcNow = deadline.AddTicks(-1);
            var skipped = h.Enqueue($"before-probe-{index}");
            await h.Complete();
            Assert.Equal(PanelJudgeOutcome.Skipped, SolResult(h, skipped).Outcome);
            Assert.Equal(2 + index, h.Sol.Calls);

            h.Time.UtcNow = deadline;
            var probe = h.Enqueue($"failed-probe-{index}");
            await h.Complete();
            Assert.Equal(3 + index, h.Sol.Calls);
            Assert.Equal(PanelJudgeOutcome.TimedOut, SolResult(h, probe).Outcome);
            health = h.Store.Health("sol");
            Assert.Equal(PanelJudgeHealthState.Suspended, health.State);
            Assert.Equal(probe.Id, health.SuspendedCaseId);
            Assert.Equal(deadline, health.SuspendedAt);
            Assert.Equal(2 + index, health.SuspensionCount);
            Assert.Equal(3 + index, health.ConsecutiveFailures);
        }
        Assert.Equal(h.Time.UtcNow.AddHours(4), health.NextProbeAt);
        Assert.Equal(TimeSpan.FromHours(4), ConductorJudgePanelBudgets.SuspensionCooldown(int.MaxValue));
    }

    [Fact]
    public async Task Both_suspended_judges_can_probe_in_a_completed_case()
    {
        using var h = new PanelTestHarness();
        h.Sonnet.Fault = PanelJudgeOutcome.InvocationFailed;
        await SuspendSol(h);
        Assert.Equal(PanelJudgeHealthState.Suspended, h.Store.Health("sol").State);
        Assert.Equal(PanelJudgeHealthState.Suspended, h.Store.Health("sonnet").State);

        h.Time.UtcNow = h.Time.UtcNow.AddMinutes(30);
        h.Sol.Fault = h.Sonnet.Fault = null;
        var probe = h.Enqueue("both-probe");
        await h.Complete();

        Assert.Equal(3, h.Sol.Calls);
        Assert.Equal(3, h.Sonnet.Calls);
        var results = h.Store.Results(probe.Id);
        Assert.Equal(2, results.Count);
        Assert.All(results, result => Assert.Equal(PanelJudgeOutcome.Valid, result.Outcome));
        Assert.Equal(PanelCaseTerminal.Completed, h.Store.Get(probe.Id)!.Terminal);
    }

    [Fact]
    public async Task Expired_probe_restarts_cooldown_and_a_watched_goal_can_probe_at_the_new_deadline()
    {
        using var h = new PanelTestHarness();
        var suspended = await SuspendSol(h);
        h.Time.UtcNow = h.Time.UtcNow.AddMinutes(30);
        var first = h.Enqueue("preserved-probe");
        var claim = Assert.IsType<PanelCase>(h.Store.ClaimNext(h.Time.UtcNow));
        Assert.Equal(first.Id, claim.Id);
        Assert.True(h.Store.ReserveCall(claim, "sol"));
        Assert.Equal(suspended, h.Store.Health("sol"));
        h.Time.UtcNow += ConductorJudgePanelBudgets.ClaimExpiry + TimeSpan.FromTicks(1);
        h.Store.ExpireStale(h.Time.UtcNow, null);
        Assert.Equal("ready", h.Store.Get(first.Id)!.Status);
        var timeout = SolResult(h, first);
        Assert.Equal(PanelJudgeOutcome.TimedOut, timeout.Outcome);
        Assert.Equal("claim-expired", timeout.Reason);
        var resuspended = h.Store.Health("sol");
        Assert.Equal(h.Time.UtcNow, resuspended.SuspendedAt);
        Assert.Equal(first.Id, resuspended.SuspendedCaseId);
        Assert.Equal(2, resuspended.SuspensionCount);
        Assert.Equal(3, resuspended.ConsecutiveFailures);
        var deadline = h.Time.UtcNow.AddHours(1);
        Assert.Equal(deadline, resuspended.NextProbeAt);

        const string otherGoal = "other-goal";
        h.Store.Start(h.Time.UtcNow, [new(otherGoal, h.Time.UtcNow)]);
        var watched = new HashSet<string> { otherGoal };
        h.Time.UtcNow = deadline.AddTicks(-1);
        var skipped = h.Store.Enqueue(first.Key with { GoalId = otherGoal, TriggerId = "before-next-probe" });
        var skippedClaim = Assert.IsType<PanelCase>(h.Store.ClaimNext(h.Time.UtcNow, watched));
        Assert.Equal(skipped.Id, skippedClaim.Id);
        Assert.False(h.Store.ReserveCall(skippedClaim, "sol"));
        Assert.Equal("judge-suspended", SolResult(h, skipped).Reason);
        h.Store.Complete(skippedClaim, PanelCaseTerminal.Completed, null, h.Time.UtcNow);
        Assert.Equal(resuspended, h.Store.Health("sol"));

        h.Time.UtcNow = deadline;
        var probe = h.Store.Enqueue(first.Key with { GoalId = otherGoal, TriggerId = "next-probe" });
        var probeClaim = Assert.IsType<PanelCase>(h.Store.ClaimNext(h.Time.UtcNow, watched));
        Assert.Equal(probe.Id, probeClaim.Id);
        Assert.True(h.Store.ReserveCall(probeClaim, "sol"));
        h.Store.RecordResult(probeClaim, new("sol", PanelJudgeOutcome.Valid, 0, PanelTestHarness.Answer(probe.Id), ""));
        h.Store.Complete(probeClaim, PanelCaseTerminal.Completed, null, h.Time.UtcNow);
        var recovered = h.Store.Health("sol");
        Assert.Equal(PanelJudgeHealthState.Active, recovered.State);
        Assert.Equal(2, recovered.SuspensionCount);

        var reclaimed = Assert.IsType<PanelCase>(h.Store.ClaimNext(h.Time.UtcNow));
        Assert.Equal(claim.Id, reclaimed.Id);
        Assert.False(h.Store.ReserveCall(reclaimed, "sol"));
        Assert.Equal(timeout, SolResult(h, first));
        h.Store.Complete(claim, PanelCaseTerminal.Completed, null, h.Time.UtcNow);
        h.Store.Complete(reclaimed, PanelCaseTerminal.Completed, null, h.Time.UtcNow);
        Assert.Equal(recovered, h.Store.Health("sol"));
    }

    [Fact]
    public async Task Shutdown_applies_a_recorded_valid_probe_before_releasing_its_case()
    {
        using var h = new PanelTestHarness();
        var suspended = await SuspendSol(h);
        h.Time.UtcNow = h.Time.UtcNow.AddMinutes(30);
        h.Sol.Fault = null;
        var probe = h.Enqueue("shutdown-probe");
        h.Host.ServiceTick(h.Kernel);
        await PanelTestHarness.Signal(Assert.IsAssignableFrom<Task>(h.Host.CurrentCase), "probe result recorded");
        Assert.Equal(PanelJudgeOutcome.Valid, SolResult(h, probe).Outcome);
        Assert.Equal(suspended, h.Store.Health("sol"));

        h.Host.Stop();

        Assert.Equal("ready", h.Store.Get(probe.Id)!.Status);
        Assert.Equal(PanelJudgeOutcome.Valid, SolResult(h, probe).Outcome);
        var recovered = h.Store.Health("sol");
        Assert.Equal(PanelJudgeHealthState.Active, recovered.State);
        Assert.Equal(0, recovered.ConsecutiveFailures);
        Assert.Null(recovered.SuspendedAt);
        Assert.Null(recovered.SuspendedCaseId);
        Assert.Equal(suspended.SuspensionCount, recovered.SuspensionCount);
    }

    private static async Task<PanelJudgeHealth> SuspendSol(PanelTestHarness h)
    {
        h.Sol.Fault = PanelJudgeOutcome.InvocationFailed;
        h.Enqueue("failure-one");
        await h.Complete();
        h.Enqueue("failure-two");
        await h.Complete();
        return h.Store.Health("sol");
    }

    private static PanelJudgeResult SolResult(PanelTestHarness h, PanelCase item) =>
        Assert.Single(h.Store.Results(item.Id), result => result.Judge == "sol");
}
