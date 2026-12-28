using System.Text.Json;
using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class OperatorIntentAdjudicationTestsDeveloperOwnedRoute
{
    private const string Candidate = "0123456789abcdef0123456789abcdef01234567";
    private const string Feedback = "Operator explanation";

    [Theory]
    [InlineData(AgentRole.Tester, true, AgentRole.Developer)]
    [InlineData(AgentRole.Tester, false, AgentRole.Tester)]
    [InlineData(AgentRole.Developer, true, AgentRole.Developer)]
    public async Task Route_retries_owner_and_reports_next_role(AgentRole namedRole, bool open, AgentRole expectedRole)
    {
        var root = Directory.CreateTempSubdirectory("mcg-adjudicate-route-").FullName;
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = GoalLifecycleCommands.CreateAndActivateGoal(kernel, DefaultAgents(),
                "Fix Calculate in src/Changed.cs so it includes the final item.");
            var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
            var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
            foreach (var task in goal.Tasks.TakeWhile(task => task.Id != tester.Id))
            {
                kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("worker", "prepare", root, DateTimeOffset.UtcNow));
                if (task == developer)
                    kernel.RecordDispatchResultCommit(goal.Id, task.Id, Candidate);
                kernel.RecordTaskVerification(goal.Id, task.Id, new TaskVerificationRecord(
                    "prepare", root, 0, "ok", "", DateTimeOffset.UtcNow, HasCommittedChanges: task == developer));
            }
            Assert.Equal(WorkTaskStatus.Completed, developer.Status);
            var finding = new ReviewFinding("source-gap", open ? ReviewFindingState.Open : ReviewFindingState.Resolved,
                new("src/Changed.cs", "Calculate"), "The calculation drops the final item.",
                FindingSeverity.Blocking, FindingCategory.Correctness);
            kernel.RecordTaskDispatch(goal.Id, tester.Id, new TaskDispatchRecord(
                "worker", "test", root, DateTimeOffset.UtcNow, BaseCommit: Candidate));
            kernel.RecordTaskVerification(goal.Id, tester.Id, new TaskVerificationRecord(
                "test", root, 1, "failed", "", DateTimeOffset.UtcNow, ReviewedCommit: Candidate,
                MergedReviewFindings: [finding]));
            kernel.ReportTaskProgress(goal.Id, tester.Id, WorkTaskStatus.Failed, "Tester verification failed.");
            Assert.Equal(WorkTaskStatus.Failed, tester.Status);
            Assert.Equal(finding, Assert.Single(tester.LastVerification!.MergedReviewFindings!));

            var named = goal.Tasks.Single(task => task.RequiredRole == namedRole);
            var store = new SqliteOperatorIntentStore(Path.Combine(root, "operator-intents.db"), Path.Combine(root, "logs"));
            var coordinator = new OperatorIntentCoordinator(store, decisions: CollaborationItemStore.ForDirectory(root),
                goalStateVersionResolver: _ => 7);
            var id = Guid.NewGuid().ToString("N");
            var payload = new AdjudicateOperatorIntentPayload("route", Feedback, ["receipt-1"], 7, root,
                Cause: "MainDriftConflict");
            await store.EnqueueAsync(new OperatorIntentRecord(
                id, id, OperatorIntentVerbs.Adjudicate, goal.Id.Value, named.Id.Value,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                [], "operator", "cli", "local-process", DateTimeOffset.UtcNow, ActorKind: OperatorActorKind.Human));

            Assert.True(coordinator.ExecutePending(kernel, goal).MutatedGoalState);
            coordinator.CompletePersisted([goal.Id]);
            var intent = await store.GetAsync(id);
            Assert.Equal(OperatorIntentStatus.Applied, intent!.Status);
            var retried = goal.Tasks.Single(task => task.RequiredRole == expectedRole);
            Assert.Equal(WorkTaskStatus.Assigned, retried.Status);
            Assert.Equal(Feedback, retried.AcceptedRetryFeedback?.Message);
            Assert.Equal(RetryCause.MainDriftConflict, retried.PendingRetryCause);
            Assert.Equal(retried.Id, Assert.Single(goal.Timeline,
                entry => entry.Kind == ProgressKind.TaskRetried && entry.Message == Feedback).TaskId);
            if (expectedRole == AgentRole.Developer)
                Assert.Null(tester.AcceptedRetryFeedback);
            Assert.StartsWith($"Applied adjudicate to goal {goal.Id.Value[..8]} task {named.Id.Value[..8]}.", intent.Outcome);
            Assert.EndsWith($" next-role={expectedRole}", intent.Outcome);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
