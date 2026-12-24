using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

// Parallel-safe: each theory row has a private source tree and an injected landing scope.
public sealed class RecoveryFailureSourceAttributionCompatibilityTests
{
    private const string Project = "tests/P/P.csproj";
    private const string RootPath = "tests/P/RootOnly.cs";
    private const string WorktreePath = "tests/P/WorktreeOnly.cs";

    [Theory]
    [InlineData(Scenario.NonHomeRepository, false, 0)]
    [InlineData(Scenario.EmptyChangedPaths, false, 0)]
    [InlineData(Scenario.EmptyFailingIdentities, false, 0)]
    [InlineData(Scenario.NoWorktree, true, 1)]
    [InlineData(Scenario.WorktreeOnlyIdentity, true, 2)]
    [InlineData(Scenario.RepositoryOnlyIdentity, true, 2)]
    public void Check_CompatibilityCases_MatchesIndependentSourceResolution(
        Scenario scenario, bool expected, int expectedRequests)
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var (_, goal) = SoftwareGoal();
            var worktree = GoalWorktreeLayout.WorktreePath(root, goal.Id);
            Directory.CreateDirectory(Path.Combine(root, "tests/P"));
            File.WriteAllText(Path.Combine(root, RootPath), "namespace N; public class RootOnly {}");
            if (scenario != Scenario.NoWorktree)
            {
                Directory.CreateDirectory(Path.Combine(worktree, "tests/P"));
                File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: synthetic");
                File.WriteAllText(Path.Combine(worktree, WorktreePath), "namespace N; public class WorktreeOnly {}");
            }
            Assert.Equal(scenario == Scenario.NoWorktree ? null : worktree,
                GoalWorktreeLayout.TryResolve(root, goal.Id));

            var worktreeIdentity = scenario == Scenario.WorktreeOnlyIdentity;
            string[] changedPaths = scenario == Scenario.EmptyChangedPaths ? [] : [worktreeIdentity ? WorktreePath : RootPath];
            string[] failures = scenario == Scenario.EmptyFailingIdentities ? [] : [worktreeIdentity ? "N.WorktreeOnly.Fact" : "N.RootOnly.Fact"];
            var request = new FindingEvidenceRequest([new(Project, worktreeIdentity ? "WorktreeOnly" : "RootOnly")],
                Repository: scenario == Scenario.NonHomeRepository ? "another-repository" : null);
            var batch = new FindingEvidenceBatch("failure-source", "synthetic selection", request, [], []);
            var driver = MakeDriver(executionDirectory: root, getLandingFileScopes: _ => changedPaths);
            var checkouts = new List<string>();
            driver.FindingFailureSources = checkout =>
            {
                checkouts.Add(checkout);
                return new(checkout);
            };
            var actual = driver.EveryFailingTestIsInsideCandidateChanges(goal, batch, failures);
            Assert.Equal(expected, actual);
            Assert.Equal(expectedRequests, checkouts.Count);
            if (scenario == Scenario.NoWorktree) Assert.Equal(root, Assert.Single(checkouts));

            // Injecting filesystem reads bypasses the shared index and resolves declarations afresh.
            driver.FindingFailureSources = checkout => new(checkout, read: File.ReadAllText);
            Assert.Equal(actual, driver.EveryFailingTestIsInsideCandidateChanges(goal, batch, failures));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Check_ProjectContainmentAndRepositoryBoundaryEvenWithCachedHomeVerdict()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            const string siblingPath = "tests/P-other/OtherProject.cs";
            var (_, goal) = SoftwareGoal();
            var worktree = GoalWorktreeLayout.WorktreePath(root, goal.Id);
            Directory.CreateDirectory(Path.Combine(root, "tests/P-other"));
            Directory.CreateDirectory(Path.Combine(worktree, "tests/P"));
            File.WriteAllText(Path.Combine(root, siblingPath), "namespace N; public class OtherProject {}");
            File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: synthetic");
            File.WriteAllText(Path.Combine(worktree, WorktreePath), "namespace N; public class WorktreeOnly<T> {}");
            File.WriteAllText(Path.Combine(worktree, "tests/P/Unchanged.cs"), "namespace N; public class Unchanged {}");
            Assert.Equal(worktree, GoalWorktreeLayout.TryResolve(root, goal.Id));
            Assert.False(File.Exists(Path.Combine(root, WorktreePath)));

            var landingReads = 0;
            var driver = MakeDriver(executionDirectory: root, getLandingFileScopes: _ =>
            {
                landingReads++;
                return [WorktreePath, siblingPath];
            });
            driver.RecoveryCandidateRevision = _ => "candidate-1";
            driver.PreTesterMainRevision = _ => "integration-1";
            var request = new FindingEvidenceRequest([new(Project, "WorktreeOnly")]);
            var batch = new FindingEvidenceBatch("failure-source", "synthetic selection", request, [], []);
            string[] failures = ["N.WorktreeOnly<int>.Fact(value: 1)"];

            Assert.True(driver.EveryFailingTestIsInsideCandidateChanges(goal, batch, failures));
            Assert.Equal(1, landingReads);
            Assert.True(driver.EveryFailingTestIsInsideCandidateChanges(goal, batch, failures));
            Assert.False(driver.EveryFailingTestIsInsideCandidateChanges(goal,
                batch with { TypedRequest = request with { Repository = "another-repository" } }, failures));
            Assert.Equal(1, landingReads);

            Assert.False(driver.EveryFailingTestIsInsideCandidateChanges(goal, batch, ["N.Unchanged.Fact"]));
            Assert.False(driver.EveryFailingTestIsInsideCandidateChanges(goal, batch, ["N.OtherProject.Fact"]));
            Assert.Equal(3, landingReads);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    public enum Scenario
    {
        NonHomeRepository,
        EmptyChangedPaths,
        EmptyFailingIdentities,
        NoWorktree,
        WorktreeOnlyIdentity,
        RepositoryOnlyIdentity
    }
}
