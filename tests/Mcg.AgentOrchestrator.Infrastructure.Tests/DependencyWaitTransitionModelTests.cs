using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.App.Orchestration.DependencyWaitTransitions;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class DependencyWaitTransitionModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly GoalId Dependent = new(new string('a', 32));
    private static readonly Binding First = new(Dependent, new string('b', 32));
    private static readonly Binding Next = new(Dependent, new string('c', 32));
    private static readonly Event.DependencyObserved ObserveFirst = new(First, "waiting on dependency bbbbbbbb");
    private static readonly Event.OwningTick TickFirst = new(First, "blocker=landing/review: proof missing");

    [Fact]
    public void DocumentedStates_ReachNamedExitsWithinTheirBounds()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var section = doc[doc.IndexOf("## M5.", StringComparison.Ordinal)..doc.IndexOf("## M6.", StringComparison.Ordinal)];
        var states = Regex.Match(section, @"\*\*States\.\*\* ([^.]+)\.");
        Assert.True(states.Success, "Missing M5 state list.");
        Assert.Equal(Enum.GetNames<Stage>(), Regex.Split(states.Groups[1].Value, ", and |, "));
        var rows = section.Split('\n').Where(line => line.StartsWith("| ", StringComparison.Ordinal))
            .Skip(2).Select(line => line.Split('|').Skip(1).SkipLast(1).Select(cell => cell.Trim()).ToArray()).ToArray();
        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.Contains("`DependencyWaitTransitions.Apply`", row[3], StringComparison.Ordinal));
        Assert.DoesNotContain("proposed", section, StringComparison.OrdinalIgnoreCase);
        var gap = Assert.Single(doc.Split('\n'), line => line.StartsWith("16. **M5 Waiting.**", StringComparison.Ordinal));
        var followup = Assert.Single(doc.Split('\n'), line => line.StartsWith("5. **Dependency waits.**", StringComparison.Ordinal));
        Assert.All(new[] { gap, followup }, line =>
        {
            Assert.Contains("DependencyWaitTransitions.Apply", line, StringComparison.Ordinal);
            Assert.DoesNotContain("proposed", line, StringComparison.OrdinalIgnoreCase);
        });

        var ageRow = Assert.Single(rows, row => row[0] == "Waiting" && row[2] == "AgedOut");
        var hours = Regex.Match(ageRow[1], @"\b(\d+) hours\b");
        Assert.True(hours.Success, "Missing M5 wait bound in hours.");
        var deadline = Start.AddHours(int.Parse(hours.Groups[1].Value, CultureInfo.InvariantCulture));
        Assert.Equal(Start.AddHours(24), deadline);

        var waiting = StartWait();
        var released = Apply(waiting, new Event.DependencyLanded(), deadline);
        Assert.Equal((Result.Applied, Stage.Released), (released.Result, released.Stage));
        Assert.IsType<Effect.ClearWait>(released.Effect);
        Assert.Null(released.HoldReason);

        foreach (var status in new[] { "Failed", "Retired", "Cancelled", "Superseded" })
        {
            var escalated = Apply(waiting, Terminal(status), deadline);
            Assert.Equal((Result.Applied, Stage.Escalated), (escalated.Result, escalated.Stage));
            Assert.Equal($"dependency-terminal-without-landing: bbbbbbbb state={status}", escalated.HoldReason);
            Assert.True(escalated.RequiresPerson);
            Assert.Equal(Start, Assert.IsType<Effect.ObserveWait>(escalated.Effect).Wait.Since);
        }

        Assert.Equal(Result.Replay, Apply(waiting, TickFirst, deadline.AddTicks(-1)).Result);
        var agedOut = Apply(waiting, TickFirst, deadline);
        Assert.Equal((Result.Applied, Stage.AgedOut), (agedOut.Result, agedOut.Stage));
        Assert.True(agedOut.RequiresPerson);
        Assert.Contains(TickFirst.BlockerContext, agedOut.HoldReason, StringComparison.Ordinal);
        Assert.IsType<Effect.ObserveWait>(agedOut.Effect);

        var dropped = Apply(State.Absent, Terminal("Cancelled"), Start);
        Assert.Equal((Result.Applied, Stage.EdgeDropped), (dropped.Result, dropped.Stage));
        Assert.Equal(new GoalId(First.DependencyIds), Assert.IsType<Effect.DropEdge>(dropped.Effect).Dependency);
    }

    [Fact]
    public void RestartAndReplay_KeepPersistedClock_UntilDifferentBindingStarts()
    {
        var kind = $"dependency:{First.DependencyIds}/dependency-wait";
        var restored = State.FromPersisted(Dependent, new GoalLandingBlocker(
            kind, ObserveFirst.Reason, kind + ":" + First.DependencyIds, Start, "conductor", "next-tick"));
        Assert.Equal(Start, restored.Current!.Since);

        foreach (var change in new Event[] { new Event.Restart(), ObserveFirst, TickFirst })
        {
            var replay = Apply(restored, change, Start.AddHours(23));
            Assert.Equal(Result.Replay, replay.Result);
            Assert.Same(restored, replay.State);
            Assert.Null(replay.Effect);
        }

        var deadline = Start.AddHours(24);
        var expired = Apply(restored, TickFirst, deadline);
        var persisted = State.FromPersisted(Dependent, new GoalLandingBlocker(
            kind, expired.HoldReason!, kind + ":" + First.DependencyIds, Start, "conductor", "next-tick"));
        Assert.Equal(Stage.AgedOut, persisted.Current!.Stage);
        Assert.Equal(Start, persisted.Current.Since);
        Assert.Equal(Result.Rejected, Apply(persisted, ObserveFirst, deadline.AddHours(1)).Result);

        var readmitted = Apply(persisted, new Event.DependencyLanded(), deadline);
        Assert.Equal(Stage.AgedOut, readmitted.State.Terminal[First].Stage);
        Assert.Null(readmitted.HoldReason);
        var newWait = Apply(readmitted.State, new Event.DependencyObserved(Next, "waiting on dependency cccccccc"),
            deadline.AddHours(1));
        Assert.Equal((Result.Applied, Stage.Waiting), (newWait.Result, newWait.Stage));
        Assert.Equal(deadline.AddHours(1), Assert.IsType<Effect.ObserveWait>(newWait.Effect).Wait.Since);
    }

    [Fact]
    public void TerminalBindingsRejectRevival_AndOnlyLandingCanClearAHold()
    {
        var waiting = StartWait();
        var deadline = Start.AddHours(24);
        Decision[] exits =
        [
            Apply(waiting, new Event.DependencyLanded(), deadline),
            Apply(waiting, Terminal("Failed"), deadline),
            Apply(State.Absent, Terminal("Superseded"), Start),
            Apply(waiting, TickFirst, deadline)
        ];

        foreach (var exit in exits)
        {
            var observation = Apply(exit.State, ObserveFirst, deadline.AddHours(1));
            Assert.Equal(Result.Rejected, observation.Result);
            Assert.Equal(exit.Stage, observation.Stage);
            Assert.Same(exit.State, observation.State);
            Assert.Null(observation.Effect);

            var tick = Apply(exit.State, TickFirst, deadline.AddHours(1));
            Assert.Equal(Result.Rejected, tick.Result);
            Assert.Equal(exit.Stage, tick.Stage);
            Assert.Same(exit.State, tick.State);
            Assert.NotNull(tick.HoldReason);
            Assert.Null(tick.Effect);

            foreach (var change in new Event[] { new Event.Restart(), Terminal("Retired"), Terminal("Cancelled") })
            {
                var replay = Apply(exit.State, change, deadline.AddHours(1));
                Assert.Equal(Result.Replay, replay.Result);
                Assert.Same(exit.State, replay.State);
                Assert.Null(replay.Effect);
            }
        }

        var unboundDeadline = Apply(State.Absent, TickFirst, deadline);
        Assert.Equal(Result.Rejected, unboundDeadline.Result);
        Assert.NotNull(unboundDeadline.HoldReason);
        Assert.Null(unboundDeadline.Effect);
    }

    private static State StartWait()
    {
        var decision = Apply(State.Absent, ObserveFirst, Start);
        Assert.Equal((Result.Applied, Stage.Waiting), (decision.Result, decision.Stage));
        return decision.State;
    }

    private static Event Terminal(string status) => status is "Cancelled" or "Superseded"
        ? new Event.DependencyCancelledOrSuperseded(First, status)
        : new Event.DependencyFailedOrRetired(First, status);
}
