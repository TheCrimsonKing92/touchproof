using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: every scenario owns its repository, storage roots and coordinator.
public sealed class AcceptanceCohortWorkflowTestsBackgroundGateMembership : AcceptanceCohortWorkflowBackgroundSupport
{
    internal static string DescribeActiveRoots(ConductorAcceptanceCapacitySnapshot snapshot, TimeSpan elapsedSinceRelease)
    {
        var header = FormattableString.Invariant(
            $"elapsed_since_release_ms={elapsedSinceRelease.TotalMilliseconds:F0} active_roots={snapshot.ActiveRootCount}");
        if (snapshot.ActiveRootCount == 0)
            return $"{header}; no active roots.";

        var roots = snapshot.ActiveRoots.Select(root =>
            $"[key={root.Key} members={string.Join(",", root.MemberGoalIds.OrderBy(id => id, StringComparer.Ordinal))} " +
            $"started_at={root.StartedAt.ToString("O", CultureInfo.InvariantCulture)}]");
        return $"{header}; {string.Join(" ", roots)}";
    }

    [Theory]
    [InlineData("succeeded")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task BackgroundCohortGate_TerminalRunReleasesMembersWhileDisjointRunRemainsActive(
        string terminalState)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        var cleanupContext = CreateIsolatedCleanupContext(repo);
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goals = Enumerable.Range(0, 5)
                .Select(index => CreateCompletedGoal(kernel, $"Terminal cohort member {index}", repo))
                .ToArray();
            using var unusedStarted = new ManualResetEventSlim();
            using var unusedRelease = new ManualResetEventSlim();
            var driver = new ConductorDriver(
                kernel,
                OrchestratorWorkspace.ForDirectory(repo),
                new BlockingAcceptanceVerifier(
                    unusedStarted,
                    unusedRelease,
                    new AcceptanceVerificationResult(
                        Passed: true,
                        Skipped: false,
                        ExitCode: 0,
                        OutputTail: null,
                        Checks: [],
                        TestResultPaths: [])),
                AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(),
                cleanupHooks: cleanupContext.Hooks);
            var ownerSelection = TestSelection(goals[0], goals[1]);
            var disjointSelection = TestSelection(goals[2], goals[3]);
            var releasedSelection = TestSelection(goals[0], goals[4]);
            var ownerCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disjointCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasedCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Assert.True(driver.TryRegisterCohortGateRunForTests(ownerSelection, ownerCompletion));
            Assert.True(driver.TryRegisterCohortGateRunForTests(disjointSelection, disjointCompletion));
            Assert.Equal(2, driver.GetActiveAcceptanceCohortCapacity().ActiveRootCount);

            switch (terminalState)
            {
                case "succeeded":
                    ownerCompletion.SetResult();
                    await ownerCompletion.Task;
                    break;
                case "failed":
                    ownerCompletion.SetException(new InvalidOperationException("controlled cohort failure"));
                    await Assert.ThrowsAsync<InvalidOperationException>(async () => await ownerCompletion.Task);
                    break;
                case "cancelled":
                    ownerCompletion.SetCanceled();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ownerCompletion.Task);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown terminal state '{terminalState}'.");
            }

            var activeMembers = driver.GetActiveCohortGateMemberGoalIds();
            Assert.DoesNotContain(goals[0].Id.Value, activeMembers);
            Assert.DoesNotContain(goals[1].Id.Value, activeMembers);
            Assert.Contains(goals[2].Id.Value, activeMembers);
            Assert.Contains(goals[3].Id.Value, activeMembers);
            Assert.True(driver.TryRegisterCohortGateRunForTests(releasedSelection, releasedCompletion));

            disjointCompletion.SetResult();
            releasedCompletion.SetResult();
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Fact]
    public void BackgroundCohortGate_SamePairCanRegisterWhenIncumbentCompletesAfterSweep()
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        var cleanupContext = CreateIsolatedCleanupContext(repo);
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goals = Enumerable.Range(0, 2)
                .Select(index => CreateCompletedGoal(kernel, $"Same-pair cohort member {index}", repo))
                .ToArray();
            using var unusedStarted = new ManualResetEventSlim();
            using var unusedRelease = new ManualResetEventSlim();
            var driver = new ConductorDriver(
                kernel,
                OrchestratorWorkspace.ForDirectory(repo),
                new BlockingAcceptanceVerifier(
                    unusedStarted,
                    unusedRelease,
                    new AcceptanceVerificationResult(
                        Passed: true,
                        Skipped: false,
                        ExitCode: 0,
                        OutputTail: null,
                        Checks: [],
                        TestResultPaths: [])),
                AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(),
                cleanupHooks: cleanupContext.Hooks);
            var selection = TestSelection(goals[0], goals[1]);
            var incumbentCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var replacementCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Assert.True(driver.TryRegisterCohortGateRunForTests(selection, incumbentCompletion));
            var registered = false;
            var exception = Record.Exception(() =>
                registered = driver.TryRegisterCohortGateRunForTests(
                    selection,
                    replacementCompletion,
                    incumbentCompletion.SetResult));

            Assert.Null(exception);
            Assert.True(registered);
            replacementCompletion.SetResult();
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    private static ConductorAcceptanceCohortSelection TestSelection(Goal first, Goal second)
    {
        var mainRevision = new string('c', 40);
        return new ConductorAcceptanceCohortSelection(
            [
                TestProjection(first.Id, new string('a', 40), mainRevision, $"src/{first.Id.Value[..8]}.cs"),
                TestProjection(second.Id, new string('b', 40), mainRevision, $"tests/{second.Id.Value[..8]}.cs")
            ],
            []);
    }

    private static GateReadyCandidateProjection TestProjection(
        GoalId goalId,
        string branchRevision,
        string mainRevision,
        string landingPath) =>
        new(
            goalId,
            GoalLifecycleState.Verified,
            GateReadyVerificationState.Satisfied,
            ChangeRiskTier.DocsOnly,
            ConductorTransitionDecision.Auto,
            [landingPath],
            [$"production:{goalId.Value[..8]}"],
            new GateReadyMergeEvidence(
                branchRevision,
                mainRevision,
                GateReadyMergeStatus.Clean,
                GateReadyMergeReason.NoConflictsDetected));
}
