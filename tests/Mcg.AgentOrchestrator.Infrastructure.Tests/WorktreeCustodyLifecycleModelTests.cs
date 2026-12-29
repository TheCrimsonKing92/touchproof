using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.WorktreeCustodyTransitions;
using Observation = Mcg.AgentOrchestrator.Infrastructure.GoalWorktreeCustodyObservation;
using SourceArm = Mcg.AgentOrchestrator.Infrastructure.SourceArmCustodyTransitions;
using ArmState = Mcg.AgentOrchestrator.Infrastructure.SourceArmCustodyTransitions.State;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class WorktreeCustodyLifecycleModelTests
{
    [Fact]
    public void SourceArmHasOneWriter()
    {
        var workspace = Path.Combine(VerifiedRepositoryRoot.Find(), "src", "Mcg.AgentOrchestrator.Infrastructure", "Workspaces");
        var arm = File.ReadAllText(Path.Combine(workspace, "GoalAcceptanceVerifier.SourceRevertedArm.cs"));
        var continuation = File.ReadAllText(Path.Combine(workspace, "GoalAcceptanceVerifier.SourceRevertedEvidenceContinuation.cs"));
        Assert.Contains("SourceArmCustodyTransitions.RunAsync", arm);
        Assert.DoesNotContain("\"worktree\", \"remove\"", arm);
        Assert.DoesNotContain("RestorationVerified", arm + continuation);
        Assert.Contains("Custody?.RestorationOutcome == SourceArmCustodyTransitions.State.Restored", continuation);
        var fence = arm.IndexOf("if (!custody.Fence(revertedPath))", StringComparison.Ordinal);
        Assert.True(fence >= 0 && fence < arm.IndexOf("AcceptanceSourceMutation.Apply", StringComparison.Ordinal));
        var owner = File.ReadAllText(Path.Combine(workspace, "SourceArmCustodyTransitions.cs"));
        Assert.Contains("State Current { get; private set; }", owner);
        Assert.Contains("State? RestorationOutcome { get; private set; }", owner);
    }

    [Theory]
    [InlineData("clean", null)]
    [InlineData("moved", "head-moved")]
    [InlineData("tracked", "dirty-worktree")]
    [InlineData("untracked", "dirty-worktree")]
    [InlineData("other", "path-identity-mismatch")]
    public void SourceArmFenceProtectsBytes(string drift, string? reason)
    {
        using var repo = new GitTrackedEditsProbeTests.RepositoryFixture();
        var sha = repo.Git("rev-parse", "HEAD");
        var path = Path.Combine(repo.Root, "arm");
        var custody = new SourceArm.Custody(repo.Root, sha);
        custody.CheckCandidate(true);
        Assert.True(custody.Provision(repo.Root, path).Succeeded);
        var file = Path.Combine(path, "seed.txt");
        if (drift == "moved")
            repo.Git("-C", path, "commit", "--allow-empty", "-m", "Move detached HEAD");
        if (drift == "tracked") File.AppendAllText(file, " unrelated");
        if (drift == "untracked") File.WriteAllText(Path.Combine(path, "extra"), "unrelated");
        var before = File.ReadAllBytes(file);
        if (custody.Fence(drift == "other" ? repo.Root : path))
            AcceptanceSourceMutation.Apply(path, new Mcg.AgentOrchestrator.Core.FindingEvidenceMutation("seed.txt", "seed", "changed"));
        if (reason is null)
        {
            Assert.Equal(SourceArm.State.Fenced, custody.Current);
            Assert.Equal("changed", File.ReadAllText(file));
            return;
        }
        custody.Settle(_ => throw new InvalidOperationException("Unexpected removal"));
        Assert.Equal(SourceArm.State.Preserved, custody.Current);
        Assert.Equal(reason, custody.Reason);
        Assert.Contains(reason, custody.Receipt("inconclusive"));
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData("removal-threw")]
    [InlineData("directory-remains")]
    [InlineData("removal-failed")]
    [InlineData("removal-timed-out")]
    public void InterruptedSourceArmRestorationRetainsReceipt(string reason)
    {
        using var repo = new GitTrackedEditsProbeTests.RepositoryFixture();
        var tree = Path.Combine(repo.Root, "arm");
        var custody = new SourceArm.Custody(repo.Root, repo.Git("rev-parse", "HEAD"));
        bool? verified = null;
        var continuation = new SourceRevertedEvidenceContinuation(_ => null, (_, _) => { }, value => verified = value)
            { Custody = custody };
        continuation.Deferred();
        Assert.False(verified);
        custody.CheckCandidate(true);
        Assert.True(custody.Provision(repo.Root, tree).Succeeded);
        Assert.True(custody.Fence(tree));
        custody.Mutate(true);
        custody.Start();
        custody.Restore(_ => reason switch
        {
            "removal-threw" => throw new IOException("interrupted"),
            "removal-failed" => new(1, "", "failed"),
            "removal-timed-out" => new(0, "", "", DrainTimedOut: true),
            _ => new(0, "", "")
        });
        Assert.Equal(SourceArm.State.RestorationUnverified, custody.Current);
        custody.Settle(_ => throw new InvalidOperationException("Unexpected retry"));
        Assert.Equal(SourceArm.State.Preserved, custody.Current);
        Assert.Equal(SourceArm.State.RestorationUnverified, custody.RestorationOutcome);
        var receipt = custody.Receipt("run");
        Assert.Contains("outcome=RestorationUnverified", receipt);
        Assert.Contains(tree, receipt);
        Assert.Contains(reason, receipt);
        Assert.True(Directory.Exists(tree));
        continuation.Deferred();
        Assert.False(verified);
    }

    [Fact]
    public void SourceArmDocumentedExitsFireWithinTheirBounds()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var section = doc[doc.IndexOf("## K19S.", StringComparison.Ordinal)..doc.IndexOf("## K19.", StringComparison.Ordinal)];
        var inventory = Assert.Single(section.Split('\n'), line => line.StartsWith("**States.** ", StringComparison.Ordinal));
        Assert.Equal(Enum.GetNames<ArmState>(), inventory["**States.** ".Length..].TrimEnd().TrimEnd('.')
            .Split([", and ", ", "], StringSplitOptions.None));
        var rows = section.Split('\n').Where(line => line.StartsWith("| ", StringComparison.Ordinal)).Skip(2)
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries)).ToDictionary(row => Enum.Parse<ArmState>(row[1]));
        Assert.Equal(Enum.GetValues<ArmState>().Except([ArmState.Restored, ArmState.Preserved]).Order(), rows.Keys.Order());

        using var repo = new GitTrackedEditsProbeTests.RepositoryFixture();
        var sha = repo.Git("rev-parse", "HEAD");
        var path = Path.Combine(repo.Root, "arm");
        var arm = new SourceArm.Custody(repo.Root, sha);
        void Exit(ArmState from, string name, Action resolve, ArmState destination)
        {
            Assert.Equal(from, arm.Current);
            Assert.Equal(name, rows[from][2]);
            Assert.Equal("current evidence run", rows[from][3]);
            Assert.Contains(destination.ToString(), rows[from][4]);
            resolve();
            Assert.Equal(destination, arm.Current);
        }

        Exit(ArmState.Requested, nameof(arm.CheckCandidate), () => arm.CheckCandidate(false), ArmState.Preserved);
        arm = new(repo.Root, sha);
        Exit(ArmState.Requested, nameof(arm.CheckCandidate), () => arm.CheckCandidate(true), ArmState.CandidateChecked);
        Exit(ArmState.CandidateChecked, nameof(arm.Provision), () => arm.Provision(repo.Root, path), ArmState.Provisioned);
        Exit(ArmState.Provisioned, nameof(arm.Fence), () => arm.Fence(path), ArmState.Fenced);
        Exit(ArmState.Fenced, nameof(arm.Mutate), () => arm.Mutate(true), ArmState.Mutated);
        Exit(ArmState.Mutated, nameof(arm.Start), arm.Start, ArmState.Running);
        Exit(ArmState.Running, nameof(arm.Restore), () => arm.Restore(tree =>
            InfrastructureTestSupport.RunFixtureGit(repo.Root, ["worktree", "remove", "--force", tree])), ArmState.Restored);
        bool? verified = null;
        new SourceRevertedEvidenceContinuation(_ => null, (_, _) => { }, value => verified = value)
            { Custody = arm }.Deferred();
        Assert.True(verified);

        arm = new(repo.Root, sha);
        arm.CheckCandidate(true);
        arm.Provision(repo.Root, path);
        Assert.True(arm.Fence(path));
        Exit(ArmState.Fenced, nameof(arm.Mutate), () => arm.Mutate(false), ArmState.Running);
        Exit(ArmState.Running, nameof(arm.Restore), () => arm.Restore(_ => new(0, "", "")), ArmState.RestorationUnverified);
        Exit(ArmState.RestorationUnverified, nameof(arm.PreserveTree), arm.PreserveTree, ArmState.Preserved);
        arm = new(repo.Root, sha);
        arm.CheckCandidate(true);
        Exit(ArmState.CandidateChecked, nameof(arm.Provision), () => arm.Provision(repo.Root, path), ArmState.Preserved);
        Assert.Equal("path-identity-mismatch", arm.Reason);
        arm = new(repo.Root, sha);
        arm.CheckCandidate(true);
        var other = Path.Combine(repo.Root, "second");
        arm.Provision(repo.Root, other);
        Exit(ArmState.Provisioned, nameof(arm.Fence), () => arm.Fence(path), ArmState.Preserved);
    }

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
