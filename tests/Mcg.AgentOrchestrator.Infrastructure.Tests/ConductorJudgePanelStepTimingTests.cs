using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core.Conductor;

// The fixture owns the producer files, panel database, and fake judges.
public sealed class ConductorJudgePanelStepTimingTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact]
    public void FirstIdleTick_ReportsFourChildrenAndInclusiveParent()
    {
        using var fixture = new PanelIncrementalTestFixture();
        var store = fixture.Fixture.Panel.Store;
        Assert.False(store.HasSourceCursors());

        var line = Assert.Single(RunPrewalks(fixture, 1));

        Assert.True(store.HasSourceCursors());
        Assert.Empty(store.Cases());
        Assert.Contains(" judge_panel_steps=own:5:1,enrolment:1:1,housekeeping:2:1,source-read:3:1,cursor-commit:4:1 ",
            line, StringComparison.Ordinal);
        const string prefix = "prewalk_steps=";
        var partition = Assert.Single(line.Split(' '), token => token.StartsWith(prefix, StringComparison.Ordinal));
        Assert.Contains(",judge-panel:15:1,", partition, StringComparison.Ordinal);
        var partitionCpu = partition[prefix.Length..].Split(',')
            .Sum(step => long.Parse(step.Split(':')[1], CultureInfo.InvariantCulture));
        Assert.Equal(15L, partitionCpu);
        Assert.EndsWith(" cpu_ms=15", line, StringComparison.Ordinal);
    }

    [Fact]
    public void UnchangedCursors_RecordZeroCommitCallsOnSecondTick()
    {
        using var fixture = new PanelIncrementalTestFixture();

        var lines = RunPrewalks(fixture, 2);

        Assert.Collection(lines,
            first => Assert.Contains(",cursor-commit:4:1 ", first, StringComparison.Ordinal),
            second => Assert.Contains(
                " judge_panel_steps=own:5:1,enrolment:1:1,housekeeping:2:1,source-read:3:1,cursor-commit:0:0 ",
                second, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeferredTriggerWithUnchangedCursors_IsPersistedWithoutRecordingCursorCommit()
    {
        using var fixture = new PanelIncrementalTestFixture();
        var store = fixture.Fixture.Panel.Store;
        await fixture.Fixture.SaveCriteria();
        fixture.Escalate(1);
        fixture.Tick("another-goal");
        var before = store.LoadSourceState();
        var deferred = Assert.Single(before.Retained.Deferred).Value;
        Assert.Empty(store.Cases());

        var line = Assert.Single(RunPrewalks(fixture, 1));

        Assert.Equal(deferred.Trigger.TriggerId, Assert.Single(store.Cases()).Key.TriggerId);
        var after = store.LoadSourceState();
        Assert.Empty(after.Retained.Deferred);
        Assert.Equal(before.Cursors.OrderBy(entry => entry.Key, StringComparer.Ordinal),
            after.Cursors.OrderBy(entry => entry.Key, StringComparer.Ordinal));
        Assert.Contains(",cursor-commit:0:0 ", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Reader_ExposesChildTimingsAndStillReadsLegacyLines()
    {
        using var fixture = new PanelIncrementalTestFixture();
        var panel = fixture.Fixture.Panel;
        var legacyTime = panel.Time.UtcNow.AddSeconds(-1);
        var logPath = Path.Combine(panel.Root, "timings.log");
        var writer = new ConductEventLogWriter(logPath);
        writer.Append("phase-timing", null, "PHASE_TIMING tick=0 phase=prewalk prewalk_steps=judge-panel:9:1", legacyTime);
        writer.Append("phase-timing", null, Assert.Single(RunPrewalks(fixture, 1)), panel.Time.UtcNow);

        var observations = TickStepLedgerReader.Read(logPath, legacyTime);

        Assert.Equal(new TickStepObservation(legacyTime, 0, "judge-panel", 9),
            Assert.Single(observations, sample => sample.Tick == 0));
        TickStepObservation[] children =
        [
            new(panel.Time.UtcNow, 1, "enrolment", 1),
            new(panel.Time.UtcNow, 1, "housekeeping", 2),
            new(panel.Time.UtcNow, 1, "source-read", 3),
            new(panel.Time.UtcNow, 1, "cursor-commit", 4)
        ];
        foreach (var child in children)
        {
            Assert.Contains(child, observations);
            Assert.Contains(child.Step, TickStepLedgerReader.StepNames);
        }
        Assert.DoesNotContain(observations, sample => sample.Step == "own");
    }

    private static List<string> RunPrewalks(PanelIncrementalTestFixture fixture, int ticks)
    {
        var panel = fixture.Fixture.Panel;
        var clock = new ConductorTickPhaseRemainderTests.FixtureClock();
        var cpu = TimeSpan.Zero;
        var lines = new List<string>();
        var loop = new ConductorBatchLoop(utcNow: () => panel.Time.UtcNow, processCpuTime: () => cpu,
                janitorialTimestamp: clock.JanitorialTimestamp)
            .WithDiagnosticTimeProvider(clock)
            .WithJudgePanel(fixture.Host)
            .WithStepProbe(step =>
            {
                var milliseconds = step switch
                {
                    "enrolment" => 1,
                    "housekeeping" => 2,
                    "source-read" => 3,
                    "cursor-commit" => 4,
                    "judge-panel" => 5,
                    _ => 0
                };
                cpu += TimeSpan.FromMilliseconds(milliseconds);
                clock.Advance(milliseconds);
            });
        loop.Run(panel.Kernel, MakeDriver(utcNow: () => panel.Time.UtcNow), ConductorAutonomyPolicy.Conservative,
            Path.Combine(panel.Root, "stop.signal"), maxIterations: ticks, watchInterval: TimeSpan.FromMilliseconds(1),
            sleepFunc: _ => false, keepAliveWhenIdle: true, persistGoalTick: (_, _) => { },
            onTick: tick => lines.Add(ConductorBatchLoopTestsStepLedger.Phase(tick, "prewalk")));
        return lines;
    }
}
