using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: each harness owns its clock, judges, database and conduct log.
public sealed class ConductorJudgePanelSuspensionEventTests
{
    private static readonly JsonSerializerOptions LogJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Failed_probes_to_the_cap_write_one_judge_suspended_decision_event()
    {
        using var h = new PanelTestHarness();
        var health = await ReachCooldownCap(h);

        var recorded = Assert.Single(SuspensionEvents(h));
        Assert.Equal("judge-panel", recorded.EventKind);
        Assert.Null(recorded.GoalId);
        Assert.Equal("decision", recorded.Operator);
        Assert.Equal($"judge-suspended-sol-{health.SuspensionEpisode}", recorded.EventId);
        Assert.Equal(FormattableString.Invariant(
            $"JUDGE_SUSPENDED judge=sol suspensions=4 cooldown-minutes=240 since={health.SuspendedAt:O}"),
            recorded.Detail);
    }

    [Fact]
    public async Task No_judge_suspended_event_below_the_cap_for_an_active_judge_or_after_a_valid_probe()
    {
        using var h = new PanelTestHarness();
        var health = await SuspendSol(h);
        Assert.Empty(SuspensionEvents(h));
        health = await FailProbe(h, health, expectedCount: 2);
        Assert.Empty(SuspensionEvents(h));
        health = await FailProbe(h, health, expectedCount: 3);
        Assert.Empty(SuspensionEvents(h));

        health = await FailProbe(h, health, expectedCount: 4);
        Assert.Equal(PanelJudgeHealthState.Active, h.Store.Health("sonnet").State);
        var recorded = Assert.Single(SuspensionEvents(h));
        Assert.Equal($"judge-suspended-sol-{health.SuspensionEpisode}", recorded.EventId);

        h.Sol.Fault = null;
        h.Time.UtcNow = health.NextProbeAt!.Value;
        var probe = h.Enqueue("valid-probe");
        await h.Complete();
        Assert.Equal(PanelJudgeOutcome.Valid, SolResult(h, probe).Outcome);
        var restored = h.Store.Health("sol");
        Assert.Equal(PanelJudgeHealthState.Active, restored.State);
        Assert.Equal(4, restored.SuspensionCount);
        Assert.Equal(recorded, Assert.Single(SuspensionEvents(h)));

        var normal = h.Enqueue("after-restore");
        await h.Complete();
        Assert.Equal(PanelJudgeOutcome.Valid, SolResult(h, normal).Outcome);
        Assert.Equal(recorded, Assert.Single(SuspensionEvents(h)));
    }

    [Fact]
    public async Task Cap_episode_writes_once_across_ticks_cases_and_restart_and_a_new_episode_writes_again()
    {
        using var h = new PanelTestHarness();
        var original = await ReachCooldownCap(h);
        var recorded = Assert.Single(SuspensionEvents(h));

        h.Host.ServiceTick(h.Kernel);
        h.Host.ServiceTick(h.Kernel);
        var duringCooldown = h.Enqueue("during-cap-cooldown");
        await h.Complete();
        Assert.Equal(PanelJudgeOutcome.Skipped, SolResult(h, duringCooldown).Outcome);
        Assert.Equal(original, h.Store.Health("sol"));
        Assert.Equal(recorded, Assert.Single(SuspensionEvents(h)));

        h.Host.Stop();
        var reopened = new ConductorJudgePanelCaseStore(Path.Combine(h.Root, "panel.db"));
        var next = new ConductorJudgePanelHost(reopened, h.Sol, h.Sonnet, _ => h.Candidate,
            new ConductEventLogWriter(h.ConductPath, utcNow: () => h.Time.UtcNow), () => h.Time.UtcNow);
        try
        {
            Assert.Equal(original, reopened.Health("sol"));
            next.ServiceTick(h.Kernel);
            next.ServiceTick(h.Kernel);
            Assert.Equal(recorded, Assert.Single(SuspensionEvents(h)));

            var renewed = await FailProbe(h, original, expectedCount: 5, host: next);
            Assert.NotEqual(original.SuspensionEpisode, renewed.SuspensionEpisode);
            Assert.Collection(SuspensionEvents(h),
                first => Assert.Equal(recorded, first),
                second =>
                {
                    Assert.NotEqual(recorded.EventId, second.EventId);
                    Assert.Equal($"judge-suspended-sol-{renewed.SuspensionEpisode}", second.EventId);
                    Assert.Equal(FormattableString.Invariant(
                        $"JUDGE_SUSPENDED judge=sol suspensions=5 cooldown-minutes=240 since={renewed.SuspendedAt:O}"),
                        second.Detail);
                });
        }
        finally
        {
            next.Stop();
        }
    }

    private static async Task<PanelJudgeHealth> ReachCooldownCap(PanelTestHarness h)
    {
        var health = await SuspendSol(h);
        health = await FailProbe(h, health, expectedCount: 2);
        health = await FailProbe(h, health, expectedCount: 3);
        return await FailProbe(h, health, expectedCount: 4);
    }

    private static async Task<PanelJudgeHealth> SuspendSol(PanelTestHarness h)
    {
        h.Sol.Fault = PanelJudgeOutcome.InvocationFailed;
        h.Enqueue("failure-one");
        await h.Complete();
        h.Enqueue("failure-two");
        await h.Complete();
        var health = h.Store.Health("sol");
        Assert.Equal(PanelJudgeHealthState.Suspended, health.State);
        Assert.Equal(1, health.SuspensionCount);
        return health;
    }

    private static async Task<PanelJudgeHealth> FailProbe(PanelTestHarness h, PanelJudgeHealth health,
        int expectedCount, ConductorJudgePanelHost? host = null)
    {
        h.Sol.Fault = PanelJudgeOutcome.TimedOut;
        h.Time.UtcNow = health.NextProbeAt!.Value;
        var probe = h.Enqueue($"failed-probe-{expectedCount}");
        await h.Complete(host);
        Assert.Equal(PanelJudgeOutcome.TimedOut, SolResult(h, probe).Outcome);
        var suspended = h.Store.Health("sol");
        Assert.Equal(PanelJudgeHealthState.Suspended, suspended.State);
        Assert.Equal(expectedCount, suspended.SuspensionCount);
        Assert.Equal(probe.Id, suspended.SuspendedCaseId);
        return suspended;
    }

    private static PanelJudgeResult SolResult(PanelTestHarness h, PanelCase item) =>
        Assert.Single(h.Store.Results(item.Id), result => result.Judge == "sol");

    private static ConductEventRecord[] SuspensionEvents(PanelTestHarness h) =>
        File.ReadLines(h.ConductPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, LogJson)!)
            .Where(record => record.Detail.StartsWith("JUDGE_SUSPENDED", StringComparison.Ordinal))
            .ToArray();
}
