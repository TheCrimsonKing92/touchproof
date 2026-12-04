using Mcg.AgentOrchestrator.App.Orchestration;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorUpgradeDrainMachine;

public sealed class ConductorUpgradeDrainMachineTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(3);

    [Xunit.Fact]
    public void QuietFirstTickAppliesEvenAtExpiry()
    {
        var machine = new ConductorUpgradeDrainMachine("goal", Bound, 4);
        Assert.Equal(State.UpgradePending, machine.Entry.To);
        Assert.Null(machine.Entry.From);
        var transition = Assert.Single(machine.Observe(5, 0, 0, Bound, []));
        Assert.Equal(State.UpgradePending, transition.From);
        Assert.Equal(State.Applied, transition.To);
        Assert.Equal(5, transition.Tick);
        Assert.Equal(Bound, transition.Elapsed);
        Assert.Empty(machine.Observe(6, 1, 1, Bound, []));
    }

    [Xunit.Fact]
    public void DrainingWaitsForBothDispatchesAndGates()
    {
        var machine = new ConductorUpgradeDrainMachine("goal", Bound, 4);
        Assert.Equal(State.Draining, Assert.Single(machine.Observe(5, 1, 1, TimeSpan.Zero, [])).To);
        Assert.Empty(machine.Observe(6, 0, 1, TimeSpan.FromMinutes(1), []));
        Assert.Equal(State.Applied, Assert.Single(machine.Observe(7, 0, 0, TimeSpan.FromMinutes(2), [])).To);
    }

    [Xunit.Fact]
    public void ExpiryCapturesTheOutstandingWorkAndEscalatedIsAbsorbing()
    {
        var machine = new ConductorUpgradeDrainMachine("goal", Bound, 4);
        Assert.Equal(State.Draining, Assert.Single(machine.Observe(5, 0, 1, TimeSpan.Zero, [])).To);
        Assert.Empty(machine.Observe(6, 2, 1, Bound - TimeSpan.FromSeconds(1), []));
        RunningWork[] running = [new("dispatch", "first", 1), new("dispatch", "second", 2),
            new("gate", "third", 3, "gate-id")];
        var escalation = Assert.Single(machine.Observe(7, 2, 1, Bound, running));
        Assert.Equal(State.Draining, escalation.From);
        Assert.Equal(State.Escalated, escalation.To);
        Assert.Equal(running, escalation.Outstanding);
        running[0] = new("dispatch", "later", 4);
        Assert.Equal("first", escalation.Outstanding[0].GoalId);
        Assert.Empty(machine.Observe(8, 0, 0, Bound, []));
        Assert.Equal(State.Escalated, machine.Current);
    }

    [Xunit.Fact]
    public void ExpiredFirstTickWithWorkEmitsDrainingThenEscalated()
    {
        var machine = new ConductorUpgradeDrainMachine("goal", Bound, 4);
        Assert.Collection(machine.Observe(5, 0, 1, Bound, []),
            start =>
            {
                Assert.Equal(State.UpgradePending, start.From);
                Assert.Equal(State.Draining, start.To);
            },
            expiry =>
            {
                Assert.Equal(State.Draining, expiry.From);
                Assert.Equal(State.Escalated, expiry.To);
                Assert.Equal(5, expiry.Tick);
                Assert.Equal(Bound, expiry.Elapsed);
            });
    }

    [Xunit.Fact]
    public void EveryObservationAtOrPastTheBoundIsTerminal()
    {
        var observations = (from dispatches in new[] { 0, 1, 2 }
                            from gates in new[] { 0, 1 }
                            from elapsed in new[] { TimeSpan.Zero, Bound - TimeSpan.FromSeconds(1), Bound, Bound + TimeSpan.FromSeconds(1) }
                            select (dispatches, gates, elapsed)).ToArray();
        foreach (var first in observations)
        foreach (var second in observations)
        foreach (var third in observations)
        {
            var machine = new ConductorUpgradeDrainMachine("goal", Bound, 0);
            var tick = 0;
            foreach (var (dispatches, gates, elapsed) in new[] { first, second, third })
            {
                machine.Observe(++tick, dispatches, gates, elapsed, []);
                Assert.NotEqual(State.UpgradePending, machine.Current);
                if (elapsed >= Bound)
                    Assert.True(machine.Current is State.Applied or State.Escalated);
            }
        }
    }

    [Xunit.Fact]
    public void RejectsInvalidBoundsAndCounts()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConductorUpgradeDrainMachine("goal", TimeSpan.Zero, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConductorUpgradeDrainMachine("goal", -Bound, 0));
        var machine = new ConductorUpgradeDrainMachine("goal", Bound, 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => machine.Observe(1, -1, 0, TimeSpan.Zero, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => machine.Observe(1, 0, -1, TimeSpan.Zero, []));
    }
}
