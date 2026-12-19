using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each case has a private workspace, ledger, and clock.
public sealed class TaskIntentAdmissionBoundTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(59)]
    public async Task NoInterveningTick_BeforeCeiling_AppliesIntent(int minutes)
    {
        using var f = new Fixture();
        var intent = await f.SubmitVerification();
        Assert.Equal(WorkTaskStatus.Completed.ToString(), intent.SubmittedTaskStatus);
        Assert.Equal(f.Now.AddMinutes(60), intent.AdmissionExpiresAt);
        f.Now = f.Now.AddMinutes(minutes);

        var result = f.Tick();
        f.Coordinator.CompletePersisted([f.Goal.Id]);

        Assert.True(result.MutatedGoalState);
        Assert.Contains("result=applied-pending-commit", Assert.Single(result.ProgressLines));
        var stored = (await f.Store.GetAsync(intent.Id))!;
        Assert.Equal(OperatorIntentStatus.Applied, stored.Status);
        Assert.Equal(0, stored.TicksExamined);
        Assert.Single(f.Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == intent.Id);
        Assert.Empty(await f.Attention.GetAttentionQueueAsync());
    }

    [Fact]
    public async Task ChangedAttemptWithSameStatus_RejectsWithoutApplying()
    {
        using var f = new Fixture();
        f.Kernel.RecordTaskDispatch(f.Goal.Id, f.Task.Id, new("worker", "worker", f.Root, f.Now));
        await f.Repository.SaveAsync(f.Kernel);
        var intent = await f.Store.EnqueueAsync(f.Intent(OperatorIntentVerbs.Progress,
            new ProgressOperatorIntentPayload(WorkTaskStatus.Completed, "Complete original attempt")));
        Assert.Equal("Running", intent.SubmittedTaskStatus);
        Assert.Equal(f.Now.ToUniversalTime().ToString("O"), intent.SubmittedTaskAttempt);

        f.Now = f.Now.AddMinutes(1);
        f.Kernel.RecordTaskDispatch(f.Goal.Id, f.Task.Id, new("worker", "worker", f.Root, f.Now),
            allowPendingRecordedDispatchRefresh: true);
        Assert.Equal(WorkTaskStatus.Running, f.Task.Status);
        Assert.Equal(f.Now, f.Task.LastDispatch?.DispatchedAt);

        await AssertRejected(f, intent, f.Tick(), "task-changed", 0);
        Assert.Equal(WorkTaskStatus.Running, f.Task.Status);
        Assert.Null(f.Task.LastVerification);
    }

    [Fact]
    public async Task SameAttemptWithChangedStatus_RejectsWithoutApplying()
    {
        using var f = new Fixture();
        await f.Repository.SaveAsync(f.Kernel);
        var intent = await f.Store.EnqueueAsync(f.Intent(OperatorIntentVerbs.Progress,
            new ProgressOperatorIntentPayload(WorkTaskStatus.Completed, "Complete original state")));
        Assert.Equal(WorkTaskStatus.Assigned.ToString(), intent.SubmittedTaskStatus);
        f.Kernel.ReportTaskProgress(f.Goal.Id, f.Task.Id, WorkTaskStatus.Failed, "Task moved on");
        Assert.Null(f.Task.LastDispatch);

        await AssertRejected(f, intent, f.Tick(), "task-changed", 0);
        Assert.Equal(WorkTaskStatus.Failed, f.Task.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnsweredRetryClarification_ResumesOnlyIfTaskHasNotMovedOn(bool subsequentProgress)
    {
        using var f = new Fixture();
        f.Kernel.ReportTaskProgress(f.Goal.Id, f.Task.Id, WorkTaskStatus.Failed, "Work failed.");
        await f.Repository.SaveAsync(f.Kernel);
        var intent = await f.Store.EnqueueAsync(f.Intent(OperatorIntentVerbs.Retry,
            new RetryOperatorIntentPayload("Retry this work.", null, RetryCause: RetryCause.Unknown)));
        Assert.Contains("result=awaiting-retry-cause", Assert.Single(f.Tick().ProgressLines));
        Assert.Equal(nameof(WorkTaskStatus.WaitingForHuman), (await f.Store.GetAsync(intent.Id))!.SubmittedTaskStatus);

        var clarification = Assert.Single(f.Kernel.GetPendingHumanInput(f.Goal.Id));
        f.Kernel.SubmitHumanInput(clarification.Id, nameof(RetryCause.NewSourceFinding));
        Assert.Equal(WorkTaskStatus.Assigned, f.Task.Status);
        if (subsequentProgress)
            f.Kernel.ReportTaskProgress(f.Goal.Id, f.Task.Id, WorkTaskStatus.Running, "Later task progress.");
        await f.Repository.SaveAsync(f.Kernel);

        var restored = await f.Repository.LoadAsync();
        var goal = restored.GetGoal(f.Goal.Id);
        var coordinator = f.CreateCoordinator();
        using var tick = new ConductorTickStepLedger(() => TimeSpan.Zero).Activate();
        var result = coordinator.ExecutePending(restored, goal);
        coordinator.CompletePersisted([goal.Id]);
        var stored = (await f.Store.GetAsync(intent.Id))!;
        if (subsequentProgress)
        {
            Assert.False(result.MutatedGoalState);
            Assert.Equal(OperatorIntentStatus.Rejected, stored.Status);
            Assert.Contains("bound=task-changed", Assert.Single(result.ProgressLines));
            Assert.DoesNotContain(goal.Timeline, entry => entry.Kind == ProgressKind.TaskRetried);
        }
        else
        {
            Assert.True(result.MutatedGoalState);
            Assert.Equal(OperatorIntentStatus.Applied, stored.Status);
            Assert.Contains("result=retry-resumed-pending-commit", Assert.Single(result.ProgressLines));
            Assert.Equal(RetryCause.NewSourceFinding, goal.Tasks.Single().PendingRetryCause);
            Assert.Single(goal.Timeline, entry => entry.Kind == ProgressKind.TaskRetried);
        }
    }

    [Fact]
    public async Task ConfiguredExaminingTicks_CountOnceEachAndSurviveCoordinatorRestart()
    {
        using var f = new Fixture(ticksExaminedLimit: 2);
        f.Kernel.ReportTaskProgress(f.Goal.Id, f.Task.Id, WorkTaskStatus.Failed, "Worker failed.");
        await f.Repository.SaveAsync(f.Kernel);
        var intent = await f.Store.EnqueueAsync(f.Intent(OperatorIntentVerbs.Retry,
            new RetryOperatorIntentPayload("Retry this work.", null, RetryCause: RetryCause.Unknown)));

        // An offline visit can establish the clarification but does not spend a conductor tick.
        Assert.Contains("result=awaiting-retry-cause", Assert.Single(f.Visit().ProgressLines));
        Assert.Equal(0, (await f.Store.GetAsync(intent.Id))!.TicksExamined);
        for (var expected = 1; expected <= 2; expected++)
        {
            using var tick = new ConductorTickStepLedger(() => TimeSpan.Zero).Activate();
            Assert.Contains("result=awaiting-retry-cause", Assert.Single(f.Visit().ProgressLines));
            Assert.Contains("result=awaiting-retry-cause", Assert.Single(f.Visit().ProgressLines));
            var stored = (await f.Store.GetAsync(intent.Id))!;
            Assert.Equal(OperatorIntentStatus.Claimed, stored.Status);
            Assert.Equal(expected, stored.TicksExamined);
        }

        f.Coordinator = f.CreateCoordinator(ticksExaminedLimit: 2);
        await AssertRejected(f, intent, f.Tick(), "ticks-examined", 2);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(61)]
    public async Task WallCeiling_UnchangedAndUnexamined_RejectsIntent(int minutes)
    {
        using var f = new Fixture();
        var intent = await f.SubmitVerification();
        Assert.Equal(f.Now.AddMinutes(60), intent.AdmissionExpiresAt);
        f.Now = f.Now.AddMinutes(minutes);

        await AssertRejected(f, intent, f.Tick(), "wall-ceiling", 0);
    }

    [Fact]
    public async Task PersistedApplication_AfterCeiling_RecoversAsApplied()
    {
        using var f = new Fixture();
        var intent = await f.SubmitVerification();
        Assert.True(f.Tick().MutatedGoalState);
        await f.Repository.SaveAsync(f.Kernel);
        Assert.Equal(OperatorIntentStatus.Claimed, (await f.Store.GetAsync(intent.Id))!.Status);
        var restored = await f.Repository.LoadAsync();
        var goal = restored.GetGoal(f.Goal.Id);
        f.Now = f.Now.AddMinutes(61);

        var coordinator = f.CreateCoordinator();
        using var tick = new ConductorTickStepLedger(() => TimeSpan.Zero).Activate();
        var result = coordinator.ExecutePending(restored, goal);

        Assert.False(result.MutatedGoalState);
        Assert.Equal($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} goal={goal.Id.Value[..8]} result=applied-recovered",
            Assert.Single(result.ProgressLines));
        Assert.Equal(OperatorIntentStatus.Applied, (await f.Store.GetAsync(intent.Id))!.Status);
        Assert.Single(goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == intent.Id);
        Assert.Empty(await f.Attention.GetAttentionQueueAsync());
    }

    [Fact]
    public async Task UpgradeFromVersionFive_ExtendsLiveCeilingAndPreservesTerminalOutcome()
    {
        using var f = new Fixture();
        f.Now = f.Now.ToOffset(TimeSpan.FromHours(4)).AddTicks(127);
        var terminal = await f.SubmitVerification();
        await f.Store.ClaimNextAsync(f.Goal.Id.Value, OperatorIntentCoordinator.ClaimOwner);
        await f.Store.CompleteAsync(terminal.Id, OperatorIntentCoordinator.ClaimOwner, OperatorIntentStatus.Rejected,
            "Rejected by earlier policy.", f.Now);
        var claimed = await f.SubmitVerification();
        await f.Store.ClaimNextAsync(f.Goal.Id.Value, OperatorIntentCoordinator.ClaimOwner);
        var pending = await f.Store.EnqueueAsync(f.Intent(OperatorIntentVerbs.TaskGraphRepair, GraphRepairTestFixture.FiveRoles)
            with { TaskId = null });
        var oldDeadline = f.Now.AddMinutes(5);
        using (var conn = f.Store.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                ALTER TABLE operator_intents DROP COLUMN submitted_task_status;
                ALTER TABLE operator_intents DROP COLUMN submitted_task_attempt;
                ALTER TABLE operator_intents DROP COLUMN ticks_examined;
                UPDATE operator_intents SET admission_expires_at = $oldDeadline;
                UPDATE store_schema_versions SET version = 5 WHERE store_name = 'operator-intents';
                """;
            cmd.Parameters.AddWithValue("$oldDeadline", oldDeadline.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        SqliteOperatorIntentStore.Setup(f.StorePath);
        foreach (var live in new[] { claimed, pending })
        {
            var upgraded = (await f.Store.GetAsync(live.Id))!;
            Assert.Equal(live.CreatedAt.AddMinutes(60), upgraded.AdmissionExpiresAt);
            Assert.Equal(0, upgraded.TicksExamined);
            Assert.Null(upgraded.SubmittedTaskStatus);
            Assert.Null(upgraded.SubmittedTaskAttempt);
        }
        var completed = (await f.Store.GetAsync(terminal.Id))!;
        Assert.Equal(oldDeadline, completed.AdmissionExpiresAt);
        Assert.Equal("Rejected by earlier policy.", completed.Outcome);
    }

    private static async Task AssertRejected(Fixture f, OperatorIntentRecord intent,
        OperatorIntentExecutionResult result, string bound, int examinations)
    {
        Assert.False(result.MutatedGoalState);
        var stored = (await f.Store.GetAsync(intent.Id))!;
        Assert.Equal(OperatorIntentStatus.Rejected, stored.Status);
        Assert.Equal(examinations, stored.TicksExamined);
        Assert.Equal($"Rejected: task-intent-admission-expired bound={bound}.", stored.Outcome);
        Assert.Equal($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} goal={f.Goal.Id.Value[..8]} result=rejected reason=task-intent-admission-expired bound={bound}",
            Assert.Single(result.ProgressLines));
        Assert.DoesNotContain(f.Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == intent.Id);
        var item = Assert.Single(await f.Attention.GetAttentionQueueAsync());
        Assert.Equal(CollaborationItemType.Decision, item.Type);
        Assert.Equal("task-intent-admission-expired:" + intent.Id, item.CorrelationKey);
        Assert.Equal($"{intent.Verb}: task-intent-admission-expired ({bound})", item.Subject);
        Assert.Contains($"bound={bound}.", item.Body);
    }

    private sealed class Fixture : IDisposable, IClock
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "mcg-intent-bounds-" + Guid.NewGuid().ToString("N"));
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(20000);
        DateTimeOffset IClock.UtcNow => Now;
        internal AgentOrchestratorKernel Kernel { get; }
        internal Goal Goal { get; }
        internal TaskSpec Task => Goal.Tasks.Single();
        internal string StorePath { get; }
        internal SqliteOperatorIntentStore Store { get; }
        internal SqliteOrchestratorStateRepository Repository { get; }
        internal CollaborationItemStore Attention { get; }
        internal OperatorIntentCoordinator Coordinator { get; set; }

        internal Fixture(int ticksExaminedLimit = 3)
        {
            Directory.CreateDirectory(Root);
            var workspace = OrchestratorWorkspace.ForDirectory(Root);
            Kernel = new AgentOrchestratorKernel(this);
            Goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(Kernel, AgentCatalog.Default().Agents, "Task intent bounds");
            Repository = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
            StorePath = Path.Combine(workspace.OrchestratorDirectory, SqliteOperatorIntentStore.DatabaseFileName);
            Store = new SqliteOperatorIntentStore(StorePath, workspace.LogDirectory, utcNow: () => Now);
            Attention = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            Coordinator = CreateCoordinator(ticksExaminedLimit);
        }

        internal OperatorIntentCoordinator CreateCoordinator(int ticksExaminedLimit = 3) =>
            new(Store, utcNow: () => Now, decisions: Attention, goalStateVersionResolver: _ => 1L,
                ticksExaminedLimit: ticksExaminedLimit);

        internal OperatorIntentExecutionResult Visit() => Coordinator.ExecutePending(Kernel, Goal);

        internal OperatorIntentExecutionResult Tick()
        {
            using var tick = new ConductorTickStepLedger(() => TimeSpan.Zero).Activate();
            return Visit();
        }

        internal async Task<OperatorIntentRecord> SubmitVerification()
        {
            if (Task.Status != WorkTaskStatus.Completed)
                Kernel.ReportTaskProgress(Goal.Id, Task.Id, WorkTaskStatus.Completed, "Work completed.");
            await Repository.SaveAsync(Kernel);
            return await Store.EnqueueAsync(Intent(OperatorIntentVerbs.VerifyManual,
                new ManualVerificationOperatorIntentPayload(new TaskVerificationRecord(
                    "manual-verification passed", Root, 0, "Inspected the result.", "", Now,
                    ModelFitNote: "OpenAI/gpt-test - adequate"))));
        }

        internal OperatorIntentRecord Intent<T>(string verb, T payload)
        {
            var id = Guid.NewGuid().ToString("N");
            return new(id, id, verb, Goal.Id.Value, Task.Id.Value, JsonSerializer.Serialize(payload, JsonSerializerOptions.Web),
                [], "operator", "cli", "local-process", Now);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
