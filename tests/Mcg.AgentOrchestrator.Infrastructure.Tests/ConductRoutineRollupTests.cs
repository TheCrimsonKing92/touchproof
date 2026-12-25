using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;

public sealed class ConductRoutineRollupTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(int minutes) => _ticks += TimeSpan.FromMinutes(minutes).Ticks;
    }

    [Fact]
    public void CountsRoutineGoalsAndResetsAtBoundary()
    {
        var clock = new Clock();
        var rollup = new ConductRoutineRollup(clock);
        clock.Advance(30);
        Assert.Empty(rollup.DrainDue());
        rollup.Observe("goal", "GOAL goal=bbbbbbbb result=executed state=Planning", new("bbbbbbbb1", "executed", "Planning"));
        rollup.Observe("goal", "GOAL goal=aaaaaaaa result=executed state=Planning", new("aaaaaaaa1", "executed", "Planning"));
        rollup.Observe("goal", "GOAL goal=aaaaaaaa result=held state=Review", new("aaaaaaaa1", "held", "Review"));
        clock.Advance(29);
        rollup.Observe("goal-landing", "GOAL goal=aaaaaaaa result=done state=Done", new("aaaaaaaa1", "done", "Done"));
        Assert.Empty(rollup.DrainDue());

        clock.Advance(1);
        rollup.Observe("goal", "GOAL goal=aaaaaaaa result=executed state=Testing", new("aaaaaaaa1", "executed", "Testing"));
        Assert.Equal("ROUTINE_ROLLUP window_seconds=1800 goals=2 entries=aaaaaaaa:3:Done,bbbbbbbb:1:Planning",
            Assert.Single(rollup.DrainDue()));
        Assert.Empty(rollup.DrainDue());
        clock.Advance(30);
        Assert.Equal("ROUTINE_ROLLUP window_seconds=1800 goals=1 entries=aaaaaaaa:1:Testing",
            Assert.Single(rollup.DrainDue()));
        Assert.Empty(rollup.DrainDue());
    }

    [Fact]
    public void DelayedTickSkipsGapsAndKeepsDistinctIds()
    {
        var clock = new Clock();
        var rollup = new ConductRoutineRollup(clock, TimeSpan.FromMinutes(1));
        rollup.Observe("goal", "GOAL goal=12345678 result=held", new("12345678b", "held", "In\nReview"));
        rollup.Observe("goal", "GOAL goal=12345678 result=held", new("12345678a", "held", "Planning"));
        clock.Advance(2);
        rollup.Observe("goal-escalation", "GOAL goal=abcdef12 result=escalated state=AwaitingHumanInput author-eligible=true",
            new("abcdef12", "escalated", "AwaitingHumanInput"));
        clock.Advance(1);
        Assert.Equal(new[]
        {
            "ROUTINE_ROLLUP window_seconds=60 goals=2 entries=12345678a:1:Planning,12345678b:1:In_Review",
            "ROUTINE_ROLLUP window_seconds=60 goals=1 entries=abcdef12:1:AwaitingHumanInput"
        }, rollup.DrainDue());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RejectsNonpositiveWindow(int seconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConductRoutineRollup(new Clock(), TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void IgnoresAttentionAndMissingGoalIdentity()
    {
        var clock = new Clock();
        var rollup = new ConductRoutineRollup(clock);
        var fields = new GoalProgressEventFields("abcdef12", "held", "Planning");
        rollup.Observe("goal", "GOAL goal=abcdef12 result=held state=Planning owner=Operator reason=x", fields);
        rollup.Observe("goal-escalation", "GOAL goal=abcdef12 result=escalated", fields);
        rollup.Observe("acceptance", "ACCEPTANCE result=passed", fields);
        rollup.Observe("phase-timing", "PHASE_TIMING", fields);
        rollup.Observe("routine-rollup", "ROUTINE_ROLLUP", fields);
        rollup.Observe("goal", "GOAL goal=abcdef12 result=executed", null);
        rollup.Observe("goal", "GOAL goal=abcdef12 result=executed", new());
        clock.Advance(30);
        Assert.Empty(rollup.DrainDue());
    }

    [Fact]
    public void IdleTickWritesOneOutcomeAndPreservesIndividualRecords()
    {
        var directory = Directory.CreateTempSubdirectory("mcg-rollup-");
        var writer = new ConductEventLogWriter(Path.Combine(directory.FullName, ConductEventLogWriter.CurrentFileName));
        var previous = ConductorBatchLoop.CurrentConductEventLogWriter.Value;
        var clock = new Clock();
        try
        {
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = writer;
            ConductRoutineRollup.For(writer, clock);
            var tick = new List<string>();
            _ = AsyncLocalConsoleRouter.Capture(() =>
            {
                ConductorBatchLoop.EmitProgress("GOAL goal=aaaaaaaa result=executed state=Planning",
                    fields: new("aaaaaaaa1", "executed", "Planning"));
                ConductorBatchLoop.EmitProgress("GOAL goal=aaaaaaaa result=held state=Review",
                    fields: new("aaaaaaaa1", "held", "Review"));
                ConductorBatchLoop.EmitProgress("GOAL goal=bbbbbbbb result=escalated state=Failed",
                    fields: new("bbbbbbbb1", "escalated", "Failed"));
                ConductorBatchLoop.EmitDueRoutineRollups(tick);
                Assert.Empty(tick);
                clock.Advance(30);
                ConductorBatchLoop.EmitDueRoutineRollups(tick);
                clock.Advance(30);
                ConductorBatchLoop.EmitDueRoutineRollups(tick);
            });

            const string expected = "ROUTINE_ROLLUP window_seconds=1800 goals=1 entries=aaaaaaaa:2:Review";
            Assert.StartsWith(expected + " ts=", Assert.Single(tick));
            var rows = File.ReadAllLines(writer.CurrentPath).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Assert.Equal(4, rows.Length);
            AssertRoutine(rows[0], "executed");
            AssertRoutine(rows[1], "held");
            Assert.Equal("goal-escalation", rows[2].GetProperty("eventKind").GetString());
            Assert.Equal("decision", rows[2].GetProperty("operator").GetString());
            Assert.Equal("routine-rollup", rows[3].GetProperty("eventKind").GetString());
            Assert.Equal("outcome", rows[3].GetProperty("operator").GetString());
            Assert.Equal(expected, rows[3].GetProperty("detail").GetString());
        }
        finally
        {
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = previous;
            directory.Delete(recursive: true);
        }
    }

    private static void AssertRoutine(JsonElement row, string result)
    {
        Assert.Equal("goal", row.GetProperty("eventKind").GetString());
        Assert.False(row.TryGetProperty("operator", out _));
        var progress = row.GetProperty("goalProgress");
        Assert.Equal("aaaaaaaa1", progress.GetProperty("goalId").GetString());
        Assert.Equal(result, progress.GetProperty("result").GetString());
    }
}
