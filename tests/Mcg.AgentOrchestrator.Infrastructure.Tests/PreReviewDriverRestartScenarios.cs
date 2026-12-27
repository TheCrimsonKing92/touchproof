using static ConductorDriverSharedHelpers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

internal static class PreReviewDriverRestartScenarios
{
    private static string CreateTempDirectory() => ConductorDriverFixture.CreateTempDirectory();

    internal static void AssertRejectedCheckpointRecovery(bool receiptPersisted)
    {
        var root = CreateTempDirectory();
        try
        {
            var (kernel, goal) = SoftwareGoal();
            var reviewerId = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer).Id;
            var developerId = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer).Id;
            foreach (var task in goal.Tasks.TakeWhile(task => task.Id != reviewerId))
                PassVerification(kernel, goal, task);
            var authoritative = kernel.ExportGoalSnapshot(goal.Id);
            var context = FocusedPreReviewContext("retained-red-sha");
            var trx = Path.Combine(root, "failed.trx");
            var failed = PreReviewFailedTrxEvidence.FailedTrxEvidence(
                context.FocusedRequest!, trx, "ConductorDriverTests");
            var settings = new AcceptanceGateEngineSettings();
            var executions = 0;
            var checkpointRejections = 0;
            var dispatches = 0;
            var completion = new ConductorParallelAcceptanceAttemptCompletionGateForTests();
            var attemptRoot = Path.Combine(root, "attempts");
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(attemptRoot,
                TrunkBranchName.Default, isProcessAlive: _ => false,
                attemptCompletionGateForTests: completion, acquireStableSlotLease: (_, _) => null);
            FocusedEvidenceRunResult Run(Goal _, string request)
            {
                executions++;
                return failed with { Request = request };
            }
            var startingDriver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => context,
                getFindingEvidenceEngineSettings: _ => settings,
                runFocusedEvidence: Run,
                focusedEvidenceAttemptCoordinator: coordinator,
                recordPreReviewEvidence: (goalId, taskId, receipt) =>
                {
                    kernel.RecordPreReviewEvidence(goalId, taskId, receipt);
                    // Model both recovery windows: neither effect persisted, or only Red persisted.
                    if (receiptPersisted) authoritative = kernel.ExportGoalSnapshot(goalId);
                },
                retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
                    kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind),
                dispatchAndStart: _ =>
                {
                    Assert.Equal(WorkTaskStatus.Assigned, kernel.GetTask(goal.Id, developerId).Status);
                    Assert.NotNull(coordinator.TryReadLatest(goal.Id.Value)!.ReconciledAt);
                    checkpointRejections++;
                    kernel.ReplaceGoalWithSnapshot(authoritative);
                    return DispatchStartOutcome.Deferred(
                        "Critical dispatch checkpoint rejected stale state; worker start was aborted.");
                });
            startingDriver._conductorTickKernel = kernel;

            Assert.IsType<ConductorAdvanceOutcome.Held>(startingDriver.AdvanceOnce(
                goal, ConductorAutonomyPolicy.Permissive).Outcome);
            completion.RequiredHandleForTests(goal.Id.Value).CompleteForTests();
            Assert.Equal(1, executions);
            var first = coordinator.TryReadLatest(goal.Id.Value)!;
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Failed, first.Outcome);
            Assert.Null(first.ReconciledAt);
            var rejected = startingDriver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);
            Assert.Contains("Critical dispatch checkpoint rejected", Assert.IsType<ConductorAdvanceOutcome.Held>(rejected.Outcome).Reason,
                StringComparison.Ordinal);
            Assert.Equal(1, checkpointRejections);
            Assert.Equal(WorkTaskStatus.Completed, kernel.GetTask(goal.Id, developerId).Status);
            Assert.Equal(receiptPersisted ? 1 : 0, kernel.GetTask(goal.Id, reviewerId).PreReviewEvidenceHistory.Count);
            Assert.DoesNotContain(kernel.Goals.Single().Timeline,
                item => item.Kind == ProgressKind.TaskRetried && item.TaskId == developerId);
            var reconciled = coordinator.TryReadLatest(goal.Id.Value)!;
            Assert.NotNull(reconciled.ReconciledAt);

            // Inline completion makes the negative control execute twice instead of merely queuing a rerun.
            var restarted = new ConductorParallelAcceptanceAttemptCoordinator(attemptRoot,
                TrunkBranchName.Default, isProcessAlive: _ => false, runInline: true,
                acquireStableSlotLease: (_, _) => null);
            var replayRecordCalls = 0;
            var replayDriver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => context,
                getFindingEvidenceEngineSettings: _ => settings,
                runFocusedEvidence: Run,
                focusedEvidenceAttemptCoordinator: restarted,
                recordPreReviewEvidence: (goalId, taskId, receipt) =>
                {
                    replayRecordCalls++;
                    kernel.RecordPreReviewEvidence(goalId, taskId, receipt);
                },
                retryTaskWithRoundKind: (goalId, taskId, message, roundKind) =>
                    kernel.RetryTask(goalId, taskId, message, retryRoundKind: roundKind),
                dispatchAndStart: _ =>
                {
                    Assert.Equal(WorkTaskStatus.Assigned, kernel.GetTask(goal.Id, developerId).Status);
                    dispatches++;
                    return DispatchStartOutcome.Started();
                });
            replayDriver._conductorTickKernel = kernel;
            var recovered = replayDriver.AdvanceOnce(kernel.Goals.Single(), ConductorAutonomyPolicy.Permissive);

            Assert.IsType<ConductorAdvanceOutcome.Executed>(recovered.Outcome);
            Assert.Equal(1, executions);
            Assert.Equal(1, dispatches);
            Assert.Equal(receiptPersisted ? 0 : 1, replayRecordCalls);
            var current = kernel.Goals.Single();
            var receipt = Assert.Single(current.Tasks.Single(task => task.Id == reviewerId).PreReviewEvidenceHistory);
            Assert.Equal(PreReviewEvidenceDisposition.Red, receipt.Disposition);
            Assert.Equal(["ConductorDriverTests.Fails"], receipt.FailingTestIdentities);
            Assert.Equal(0, receipt.PassedCheckCount);
            Assert.Equal(1, receipt.FailedCheckCount);
            Assert.Contains(trx, receipt.EvidencePointer!, StringComparison.Ordinal);
            Assert.Equal([trx], Assert.Single(receipt.Checks).TestResultPaths);
            Assert.Single(current.Timeline.Where(item => item.Kind == ProgressKind.TaskRetried && item.TaskId == developerId));
            Assert.Single(current.Timeline.Where(item => item.Kind == ProgressKind.PreReviewEvidenceRecorded && item.TaskId == reviewerId));
            var retained = restarted.TryReadLatest(goal.Id.Value)!;
            Assert.Equal(first.AttemptId, retained.AttemptId);
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Failed, retained.Outcome);
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(first.MetadataPath)!, "*.attempt.json"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    internal static void AssertInFlightCompletionAfterRestart()
    {
        var root = CreateTempDirectory();
        try
        {
            var (kernel, goal) = SoftwareGoal();
            var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
            foreach (var task in goal.Tasks.TakeWhile(task => task.Id != reviewer.Id))
            {
                PassVerification(kernel, goal, task);
            }

            var completionGate = new ConductorParallelAcceptanceAttemptCompletionGateForTests();
            var attemptRoot = Path.Combine(root, "pre-review-evidence-attempts");
            var startingCoordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                attemptRoot, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default,
                isProcessAlive: _ => true,
                attemptCompletionGateForTests: completionGate,
                acquireStableSlotLease: (_, _) => null);
            var focusedRuns = 0;
            var dispatches = 0;
            FocusedEvidenceRunResult RunEvidence(Goal _, string request)
            {
                focusedRuns++;
                return PassingPreReviewEvidence(request);
            }

            var startingDriver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => FocusedPreReviewContext("async-sha"),
                runFocusedEvidence: RunEvidence,
                recordPreReviewEvidence: (goalId, taskId, receipt) =>
                    kernel.RecordPreReviewEvidence(goalId, taskId, receipt),
                dispatchAndStart: _ =>
                {
                    dispatches++;
                    return DispatchStartOutcome.Started();
                },
                focusedEvidenceAttemptCoordinator: startingCoordinator);

            var scheduled = startingDriver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(scheduled.Outcome);
            var heldAttempt = completionGate.RequiredHandleForTests(goal.Id.Value);
            Assert.Equal($"pre-review-evidence:{heldAttempt.Attempt.AttemptId}", held.StableIdentity);
            Assert.Equal(0, focusedRuns);
            Assert.Equal(0, dispatches);
            Assert.Equal(1, completionGate.HeldCount);

            heldAttempt.CompleteForTests();
            Assert.Equal(1, focusedRuns);

            var restartedCoordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                attemptRoot, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default,
                isProcessAlive: _ => false,
                launchOwnedProcess: _ => throw new InvalidOperationException("completed attempt must be reconciled"),
                acquireStableSlotLease: (_, _) => null);
            var restartedDriver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getPreReviewEvidenceContext: _ => FocusedPreReviewContext("async-sha"),
                runFocusedEvidence: RunEvidence,
                recordPreReviewEvidence: (goalId, taskId, receipt) =>
                    kernel.RecordPreReviewEvidence(goalId, taskId, receipt),
                dispatchAndStart: _ =>
                {
                    dispatches++;
                    return DispatchStartOutcome.Started();
                },
                focusedEvidenceAttemptCoordinator: restartedCoordinator);

            var reconciled = restartedDriver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            Assert.IsType<ConductorAdvanceOutcome.Executed>(reconciled.Outcome);
            Assert.Equal(1, focusedRuns);
            Assert.Equal(1, dispatches);
            Assert.Equal(PreReviewEvidenceDisposition.Green, reviewer.PreReviewEvidenceReceipt?.Disposition);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
