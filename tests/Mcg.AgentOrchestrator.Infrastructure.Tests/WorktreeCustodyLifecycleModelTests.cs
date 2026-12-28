using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.WorktreeCustodyTransitions;
using Observation = Mcg.AgentOrchestrator.Infrastructure.GoalWorktreeCustodyObservation;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class WorktreeCustodyLifecycleModelTests
{
    [Fact]
    public void DocumentedExitsFireWithinTheirBounds()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var section = doc[doc.IndexOf("## K19.", StringComparison.Ordinal)..doc.IndexOf("## Gaps", StringComparison.Ordinal)];
        var inventory = Assert.Single(section.Split('\n'), line => line.StartsWith("**States.** ", StringComparison.Ordinal));
        var names = inventory["**States.** ".Length..].TrimEnd().TrimEnd('.').Split([", and ", ", "], StringSplitOptions.None);
        Assert.Equal(Enum.GetNames<State>(), names);
        var rows = section.Split('\n').Where(line => line.StartsWith("| ", StringComparison.Ordinal)).Skip(2)
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries)).ToDictionary(row => Enum.Parse<State>(row[1]));
        Assert.Equal(Enum.GetValues<State>().Except([State.Prepared, State.AmbiguousPreserved]).Order(), rows.Keys.Order());
        Assert.Contains("ends automatic recovery", section);

        void Exit(State from, string name, State actual, State expected)
        {
            var row = rows[from];
            Assert.Equal(name, row[2]);
            Assert.Equal(from == State.Recovering ? "held 30-minute lease" : "current tick", row[3]);
            Assert.Contains(expected.ToString(), row[4]);
            Assert.Equal(expected, actual);
        }

        Assert.Equal(State.Missing, Enter([], () => false).State);
        Assert.Equal(State.Prepared, Enter([], () => true).State);
        var failure = new GoalOperationJournalEntry("fixture", new(new string('a', 32)),
            ConductorMissingWorktreeRecovery.Operation, GoalOperationStatus.Failed, DateTimeOffset.UnixEpoch, "inspection failed");
        Assert.Equal(State.Missing, Enter([failure], () => true).State);
        var preserved = failure with { Detail = "custody=ambiguous-preserved reason=DirtyTrackedStatus" };
        Assert.Equal(State.AmbiguousPreserved, Enter([preserved], () => throw new InvalidOperationException()).State);
        Exit(State.Missing, nameof(AfterLease), AfterLease(false), State.LeaseUnavailable);
        Exit(State.Missing, nameof(AfterLease), AfterLease(true), State.Recovering);
        Exit(State.LeaseUnavailable, nameof(Complete), Complete(State.LeaseUnavailable), State.Missing);
        Exit(State.OwnerRefused, nameof(Complete), Complete(State.OwnerRefused), State.Missing);
        Exit(State.Verified, nameof(Complete), Complete(State.Verified), State.Prepared);
        Assert.Equal(GoalWorktreeCustodyDirective.Recover, Decide(Observation.Missing));
        foreach (var observation in Enum.GetValues<Observation>().Except([Observation.Missing]))
        {
            var expected = observation switch
            {
                Observation.OwnerRefused => State.OwnerRefused,
                Observation.TransientInspection => State.Missing,
                Observation.VerifiedExisting or Observation.Restored => State.Verified,
                _ => State.AmbiguousPreserved
            };
            Assert.Equal(expected == State.Verified ? GoalWorktreeCustodyDirective.Reuse : GoalWorktreeCustodyDirective.Stop,
                Decide(observation));
            Exit(State.Recovering, nameof(AfterRecovery), AfterRecovery(observation), expected);
        }
        Assert.Equal(State.Prepared, Complete(State.Prepared));
        Assert.Equal(State.AmbiguousPreserved, Complete(State.AmbiguousPreserved));
    }
}
