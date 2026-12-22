using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Fixture = PlannerBriefAmendmentAnswerRoutingTests.Fixture;

// Parallel-safe: each test owns its goal, files, and SQLite directory. Process probes are injected.
public sealed class PlannerAmendmentExitedRecordAnswerTests
{
    private const string Objective = "Implement the current brief.\r\n\r\n## Acceptance criteria\r\n" +
        "1. Allow the existing behavior to change.\r\n\r\n## Scope\r\nPreserve the rest of the brief.";
    private const string ProposedCriterion =
        "Preserve the existing behavior for every caller. Developer owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string Answer = "Apply the proposed criterion.";

    [Fact]
    public async Task Accept_RequeuesExitedPlannerAgainstRevisedBrief()
    {
        using var f = new Fixture(objective: Objective, proposedText: ProposedCriterion);
        RestoreRunningRecord(f);

        await ApplyAcceptIntent(f);

        Assert.Single(f.Request.AnswerHistory);
        AssertRequeuedAgainstRevisedBrief(f);
    }

    [Fact]
    public async Task SupersedingHeldAnswer_RequeuesExitedPlannerAgainstRevisedBrief()
    {
        using var f = new Fixture(objective: Objective, proposedText: ProposedCriterion);
        var process = RestoreRunningRecord(f);
        f.Kernel.SubmitHumanInput(f.Request.Id, "Record a plain answer before accepting the amendment.");
        Assert.Single(f.Request.AnswerHistory);
        Assert.Null(f.Request.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Equal(WorkTaskStatus.Running, f.Planner.Status);
        Assert.Same(process, f.Planner.LastProcess);
        Assert.Null(f.Kernel.GetPlannerBriefAmendmentRevisionPending(f.Goal.Id));

        await ApplyAcceptIntent(f);

        Assert.Equal(2, f.Request.AnswerHistory.Count);
        AssertRequeuedAgainstRevisedBrief(f);
    }

    [Fact]
    public async Task Accept_PreservesRunningRecordWithLiveTrackedChild()
    {
        using var f = new Fixture(objective: Objective, proposedText: ProposedCriterion);
        var process = RestoreRunningRecord(f);
        var dispatch = f.Planner.LastDispatch;
        var child = new SpawnProcessIdentity(4243, process.StartedAt.AddSeconds(1), Path.Combine(f.Root, "child.exe"));
        File.WriteAllText(BackgroundDispatchRunner.GetHeartbeatPath(process), JsonSerializer.Serialize(new
        {
            pid = process.ProcessId,
            childPid = child.ProcessId,
            ownedPids = new[] { child.ProcessId },
            ownedProcessIdentities = new[] { new { processId = child.ProcessId, startedAt = child.StartedAt, imagePath = child.ImagePath } },
            state = "running",
            lastObservedAt = child.StartedAt,
            lastProgressAt = child.StartedAt
        }));
        var identityReads = new List<int>();

        await ApplyAcceptIntent(f, pid => pid == child.ProcessId, pid =>
        {
            identityReads.Add(pid);
            return pid == child.ProcessId ? child : null;
        });

        Assert.Equal(child.ProcessId, Assert.Single(identityReads));
        AssertRunningRecordPreserved(f, process, dispatch);
    }

    [Fact]
    public async Task Accept_PreservesRunningRecordWithoutExitFile()
    {
        using var f = new Fixture(objective: Objective, proposedText: ProposedCriterion);
        var process = RestoreRunningRecord(f);
        var dispatch = f.Planner.LastDispatch;
        File.Delete(process.ExitCodePath);
        Assert.False(File.Exists(process.ExitCodePath));

        await ApplyAcceptIntent(f);

        AssertRunningRecordPreserved(f, process, dispatch);
    }

    private static TaskProcessRecord RestoreRunningRecord(Fixture f)
    {
        var snapshot = f.Kernel.ExportGoalSnapshot(f.Goal.Id);
        var planner = Assert.Single(snapshot.Tasks, task => task.Id == f.Planner.Id.Value);
        var process = Assert.IsType<TaskProcessSnapshot>(planner.LastProcess);
        var stalePlanner = planner with
        {
            // Keep the request the fixture parsed while rewinding the round's completion record.
            LastVerification = null,
            VerificationHistory = [],
            LastProcess = process with
            {
                CompletedAt = null,
                ExitCode = null,
                ExitArtifactOrigin = DispatchExitArtifactOrigin.None,
                ExitArtifactReason = null
            }
        };
        f.Kernel.ReplaceGoalWithSnapshot(snapshot with
        {
            Tasks = snapshot.Tasks.Select(task => task.Id == planner.Id ? stalePlanner : task).ToArray()
        });

        Assert.Equal(WorkTaskStatus.WaitingForHuman, f.Planner.Status);
        var request = Assert.Single(f.Kernel.GetPendingHumanInput(f.Goal.Id));
        Assert.Equal(f.Request.Id, request.Id);
        Assert.Equal(HumanWaitKind.PlannerBriefAmendment, request.Kind);
        Assert.Equal(f.Planner.Id, request.TaskId);
        Assert.Equal(1, f.Goal.AuthoritativeBrief.Version);
        Assert.NotNull(f.Planner.LastDispatch);
        var running = Assert.IsType<TaskProcessRecord>(f.Planner.LastProcess);
        Assert.True(running.IsRunning);
        Assert.True(File.Exists(running.ExitCodePath));
        return running;
    }

    private static async Task ApplyAcceptIntent(Fixture f, Func<int, bool>? isProcessRunning = null,
        Func<int, SpawnProcessIdentity?>? readProcessIdentity = null)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(f.Root);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var goal = f.Goal;
        var payload = new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput, f.Request.Id.Value,
            goal.Id.Value, Answer, OperatorActorKind.Human, AmendmentDisposition: PlannerBriefAmendmentDisposition.Accept);
        var intent = await intents.EnqueueAsync(new OperatorIntentRecord(Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"), OperatorIntentVerbs.Answer, goal.Id.Value, null,
            JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [], "operator", "cli",
            "local-process", DateTimeOffset.UtcNow, ActorKind: OperatorActorKind.Human));
        var coordinator = new OperatorIntentCoordinator(intents,
            decisions: CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory),
            goalStateVersionResolver: _ => 0)
        {
            AnswerReconcileRunner = () => new BackgroundDispatchRunner(isStillRunning: _ => false),
            AnswerReconcileIsProcessRunning = isProcessRunning ?? (_ => false),
            AnswerReconcileReadProcessIdentity = readProcessIdentity ?? (_ => null)
        };

        Assert.True(coordinator.ExecutePending(f.Kernel, goal).MutatedGoalState);
        coordinator.CompletePersisted([goal.Id]);
        Assert.Equal(OperatorIntentStatus.Applied, (await intents.GetAsync(intent.Id))!.Status);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, f.Request.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Equal(Answer, f.Request.Answer);
    }

    private static void AssertRequeuedAgainstRevisedBrief(Fixture f)
    {
        var brief = f.Goal.AuthoritativeBrief;
        Assert.Equal(2, brief.Version);
        Assert.Equal(ProposedCriterion, Assert.Single(AcceptanceCriteriaParser.ParseDeclared(brief.Text)));
        Assert.Equal(WorkTaskStatus.Assigned, f.Planner.Status);
        Assert.Null(f.Planner.LastProcess);
        Assert.Null(f.Planner.LastDispatch);
        Assert.True(f.Request.AmendmentReplanRouted);
        Assert.Empty(f.Kernel.GetPendingHumanInput(f.Goal.Id));
        Assert.Null(f.Kernel.GetPlannerBriefAmendmentRevisionPending(f.Goal.Id));
        var retry = Assert.Single(f.Goal.Timeline, item => item.TaskId == f.Planner.Id && item.Kind == ProgressKind.TaskRetried);
        Assert.Contains($"replan against current brief v{brief.Version}.", retry.Message, StringComparison.Ordinal);
    }

    private static void AssertRunningRecordPreserved(Fixture f, TaskProcessRecord process, TaskDispatchRecord? dispatch)
    {
        Assert.Equal(2, f.Goal.AuthoritativeBrief.Version);
        Assert.Same(process, f.Planner.LastProcess);
        Assert.True(process.IsRunning);
        Assert.Same(dispatch, f.Planner.LastDispatch);
        Assert.Equal(WorkTaskStatus.Running, f.Planner.Status);
        Assert.DoesNotContain(f.Goal.Timeline, item => item.TaskId == f.Planner.Id && item.Kind == ProgressKind.TaskRetried);
    }
}
