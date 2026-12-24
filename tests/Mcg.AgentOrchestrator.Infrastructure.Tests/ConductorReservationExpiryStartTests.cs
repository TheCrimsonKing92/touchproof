using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using static ConductorDriverSharedHelpers;

// The workspace and the stdin-gated process are private to each case.
public sealed class ConductorReservationExpiryStartTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstExpiredTickStartsThePreparedDispatch(bool ownerOnEarlierDispatch)
    {
        using var fixture = new Fixture(ownerOnEarlierDispatch);
        var sawOwnerRefusal = false;
        var expiredStartAttempts = 0;
        var driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            startRecordedDispatches: goal =>
            {
                // The driver can retry a refused start during remediation in the same tick.
                if (fixture.Clock.UtcNow >= fixture.ExpiresAt)
                    expiredStartAttempts++;

                var result = fixture.Start(goal, refreshBeforeStart: sawOwnerRefusal);
                if (!sawOwnerRefusal)
                {
                    var refusal = Assert.Single(result.StartRefusals!);
                    Assert.Contains("Prepared retry reservation is owned until", refusal.Reason, StringComparison.Ordinal);
                    Assert.Null(fixture.Task.LastProcess);
                    sawOwnerRefusal = true;
                    return ConductorDriver.ClassifySubscriptionStartForConductor(new SubscriptionStartResult(
                        [new WorkerProfileDispatchResult(fixture.Task, "unused-prompt.md")],
                        result, new ParallelExecutionPlan([], []), []));
                }
                return ConductorDriver.ClassifyRecordedDispatchStartForConductor(result);
            });

        var summary = fixture.Run(driver, 2, afterSleep: () =>
        {
            if (fixture.Clock.UtcNow >= fixture.ExpiresAt)
                return;

            Assert.True(sawOwnerRefusal);
            Assert.Equal(WorkTaskStatus.Running, fixture.Task.Status);
            Assert.Null(fixture.Task.LastProcess);
            fixture.Clock.UtcNow = ownerOnEarlierDispatch ? fixture.ExpiresAt.AddTicks(1) : fixture.ExpiresAt;
        });

        Assert.Equal(2, summary.Ticks);
        Assert.Equal(1, expiredStartAttempts);
        var process = Assert.IsType<TaskProcessRecord>(fixture.Task.LastProcess);
        Assert.Equal(fixture.Process!.Id, process.ProcessId);
        Assert.Equal(fixture.DispatchAt, fixture.Task.LastDispatch!.DispatchedAt);
        Assert.Single(fixture.Goal.Timeline, evt => evt.Kind == ProgressKind.TaskProcessStarted);
        Assert.Single(fixture.Goal.Timeline, evt => evt.Kind == ProgressKind.GoalPolicyDecision &&
            evt.Message.Contains("retry reservation expired", StringComparison.Ordinal));
        Assert.Empty(fixture.Recoveries);
        Assert.Equal(fixture.InitialAttempts, fixture.AttemptCounts);

        var stored = (await fixture.Repository.LoadGoalAsync(fixture.Goal.Id))!;
        var storedTask = Assert.Single(stored.Tasks);
        Assert.Equal(process.ProcessId, storedTask.LastProcess?.ProcessId);
        var resumed = Assert.Single(storedTask.RetryAdmissionHistory!,
            receipt => receipt.Decision == RetryAdmissionDecision.ResumedReservation);
        Assert.NotNull(resumed.WorkerStartedAt);
        if (ownerOnEarlierDispatch)
            Assert.NotNull(Assert.Single(storedTask.RetryAdmissionHistory!,
                receipt => receipt.ReceiptId == fixture.Owner.ReceiptId).ReservationReleasedAt);
    }

    [Fact]
    public async Task ThirdExpiredTickReDerivesOnceEvenAfterReadmissionWasConsumed()
    {
        using var fixture = new Fixture(ownerOnEarlierDispatch: true);
        Assert.Single(fixture.Start(fixture.Goal, refreshBeforeStart: false).StartRefusals!);
        fixture.Clock.UtcNow = fixture.ExpiresAt;
        var driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            startRecordedDispatches: _ => DispatchStartOutcome.SpawnFailed("Fixture keeps the prepared start unclaimed."),
            dispatchAndStart: _ => DispatchStartOutcome.Deferred("Fixture leaves re-derived task assigned."));
        var observedTicks = new HashSet<int>();

        var summary = fixture.Run(driver, 5, durableRecovery: true, onTick: tick =>
        {
            if (tick.Tick is < 1 or > 3 || !observedTicks.Add(tick.Tick))
                return;
            if (tick.Tick < 3)
            {
                Assert.Empty(fixture.Recoveries);
                Assert.Equal(WorkTaskStatus.Running, fixture.Task.Status);
                Assert.Equal(fixture.DispatchAt, fixture.Task.LastDispatch!.DispatchedAt);
            }
            else
            {
                Assert.Single(fixture.Recoveries);
                Assert.Equal(WorkTaskStatus.Assigned, fixture.Task.Status);
                Assert.Null(fixture.Task.LastDispatch);
            }
        });

        Assert.Equal(5, summary.Ticks);
        Assert.Equal(new[] { 1, 2, 3 }, observedTicks.Order());
        Assert.Single(fixture.Goal.Timeline, evt => evt.Kind == ProgressKind.GoalPolicyDecision &&
            evt.Message.Contains("retry reservation expired", StringComparison.Ordinal));
        var decision = Assert.Single(fixture.Recoveries).TickOutcome!.Decision!;
        Assert.Collection(decision.Facts,
            fact => Assert.Equal(new("goalId", fixture.Goal.Id.Value), fact),
            fact => Assert.Equal(new("taskId", fixture.Task.Id.Value), fact),
            fact => Assert.Equal(new("receiptId", fixture.Owner.ReceiptId), fact),
            fact => Assert.Equal(new("dispatchAt", fixture.DispatchAt.ToString("O")), fact),
            fact => Assert.Equal(new("tickCount", "3"), fact));
        Assert.Equal(fixture.InitialAttempts, fixture.AttemptCounts);
        Assert.Null(fixture.Task.RetryAdmissionHoldRoute);
        Assert.NotNull(Assert.Single(fixture.Task.RetryAdmissionHistory,
            receipt => receipt.ReceiptId == fixture.Owner.ReceiptId).ReservationReleasedAt);
        var stored = (await fixture.Repository.LoadGoalAsync(fixture.Goal.Id))!;
        Assert.Null(Assert.Single(stored.Tasks).LastDispatch);
        Assert.Single(stored.Timeline, entry =>
            entry.TickOutcome?.Decision?.Stage == ReservationBlockedStartRecovery.DecisionStage);
    }

    [Fact]
    public void AStartRecordedAfterEligibilityPreventsAnyRecoveryMutation()
    {
        using var fixture = new Fixture(ownerOnEarlierDispatch: false);
        Assert.Single(fixture.Start(fixture.Goal, refreshBeforeStart: false).StartRefusals!);
        fixture.Clock.UtcNow = fixture.ExpiresAt;
        var owner = Assert.IsType<RetryAdmissionReceipt>(PreparedRetryReservation.FindBlockingOwner(fixture.Task));
        Assert.True(PreparedRetryReservation.IsExpiredUnstarted(fixture.Task, owner, fixture.Clock.UtcNow));
        var stale = AgentOrchestratorKernel.FromSnapshot(
            new OrchestratorSnapshot([fixture.Kernel.ExportGoalSnapshot(fixture.Goal.Id)], []), fixture.Clock);
        Assert.Single(fixture.Start(fixture.Goal).Tasks);
        var started = fixture.Task.LastProcess;
        Assert.NotNull(started);

        Assert.False(ReservationBlockedStartRecovery.TryRederive(
            stale, fixture.Workspace, fixture.Goal.Id, fixture.Task.Id, fixture.DispatchAt, owner.ReceiptId,
            fixture.Clock.UtcNow, 3));
        var observed = stale.GetGoal(fixture.Goal.Id);
        Assert.Equal(started.ProcessId, Assert.Single(observed.Tasks).LastProcess?.ProcessId);
        Assert.DoesNotContain(observed.Timeline, evt => evt.TickOutcome?.Decision?.Stage == ReservationBlockedStartRecovery.DecisionStage);
        var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true));
        fixture.Run(driver, 4);

        Assert.Equal(started.ProcessId, fixture.Task.LastProcess?.ProcessId);
        Assert.Equal(fixture.DispatchAt, fixture.Task.LastDispatch!.DispatchedAt);
        Assert.Equal(fixture.InitialAttempts, fixture.AttemptCounts);
        Assert.Empty(fixture.Recoveries);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = ConductorDriverTests.CreateTempDirectory();
        private readonly OrchestratorWorkspace _workspace;
        private readonly GoalId _goalId;
        private readonly TaskId _taskId;
        private Task<string>? _stdout;
        private Task<string>? _stderr;

        public Fixture(bool ownerOnEarlierDispatch)
        {
            Kernel = new AgentOrchestratorKernel(Clock);
            _workspace = OrchestratorWorkspace.ForDirectory(_root, _root);
            _ = StateDbMigrations.EnsureUpToDate(_workspace.SqliteStatePath);
            Repository = new SqliteOrchestratorStateRepository(_workspace.SqliteStatePath);
            var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(Kernel, DefaultAgents(), "Reservation expiry");
            _goalId = goal.Id;
            _taskId = goal.Tasks.Single().Id;
            var fingerprint = new RetryContextFingerprint(RetryContextFingerprint.CurrentSchemaVersion, "retry-context");
            var prior = new TaskDispatchRecord("test-worker", "cmd.exe /d /c exit 0", _root,
                Clock.UtcNow.AddMinutes(-2), RetryContextFingerprint: fingerprint, PaidRoute: PaidRouteClassification.Paid);
            Kernel.RecordTaskDispatch(_goalId, _taskId, prior);
            ExpiresAt = Clock.UtcNow.AddMinutes(5);
            var earlierOwner = ownerOnEarlierDispatch ? Reserve(fingerprint) : null;
            Kernel.RecordDispatchExecutionResult(_goalId, _taskId, new TaskVerificationRecord(
                prior.Command, _root, 1, "", "Fixture start failed before recording a process.", Clock.UtcNow));
            Assert.Equal(WorkTaskStatus.Failed, Task.Status);
            Kernel.RetryTask(_goalId, _taskId, "Retry the prepared command.", RetryCause.EnvironmentApparatusFailure);
            DispatchAt = Clock.UtcNow.AddMinutes(-1);
            Kernel.RecordTaskDispatch(_goalId, _taskId, prior with { DispatchedAt = DispatchAt });
            Owner = earlierOwner ?? Reserve(fingerprint);
            InitialAttempts = AttemptCounts;
        }

        public MutableClock Clock { get; } = new();
        public AgentOrchestratorKernel Kernel { get; }
        public OrchestratorWorkspace Workspace => _workspace;
        public SqliteOrchestratorStateRepository Repository { get; }
        public Goal Goal => Kernel.GetGoal(_goalId);
        public TaskSpec Task => Kernel.GetTask(_goalId, _taskId);
        public RetryAdmissionReceipt Owner { get; }
        public DateTimeOffset ExpiresAt { get; }
        public DateTimeOffset DispatchAt { get; }
        public Process? Process { get; private set; }
        public (int Retries, int Dispatches) InitialAttempts { get; }
        public (int Retries, int Dispatches) AttemptCounts => (
            Goal.Timeline.Count(evt => evt.Kind == ProgressKind.TaskRetried),
            Goal.Timeline.Count(evt => evt.Kind == ProgressKind.TaskDispatchRecorded));
        public IEnumerable<ProgressEvent> Recoveries => Goal.Timeline.Where(evt =>
            evt.TickOutcome?.Decision?.Stage == ReservationBlockedStartRecovery.DecisionStage);

        private RetryAdmissionReceipt Reserve(RetryContextFingerprint fingerprint)
        {
            var result = Kernel.RecordPreparedRetryAdmission(_goalId, _taskId, fingerprint, PaidRouteClassification.Paid,
                Clock.UtcNow, reservationOwnerId: "other-owner", reservationLeaseExpiresAt: ExpiresAt);
            Assert.Equal(RetryAdmissionDecision.Allowed, result.Decision);
            Assert.Equal(RetryAdmissionRoute.SameRole, result.Receipt.Route);
            return result.Receipt;
        }

        public ProcessBatchExecutionResult Start(Goal goal, bool refreshBeforeStart = true) =>
            new GoalDispatchOperations(resolveHome: _ => OrchestratorHome.ForInstallRoot(_root))
                .StartDispatches(Kernel, _workspace, goal,
                    refreshBeforeStart: refreshBeforeStart,
                    checkpointBeforeWorkerStart: (kernel, _, _, _) => Repository.SaveAsync(kernel).GetAwaiter().GetResult(),
                    runner: new BackgroundDispatchRunner(launchGate: TestDispatchLaunchGates.AllowAll,
                        clock: Clock, disableProcessStart: false, startProcess: StartGatedProcess),
                    sandboxOptions: new WorkerSandboxOptions(false, WorkerSandboxOptions.DefaultAccount,
                        WorkerSandboxOptions.DefaultCredentialTarget));

        public BatchLoopSummary Run(ConductorDriver driver, int ticks, Action? afterSleep = null,
            Action<BatchTickSummary>? onTick = null, bool durableRecovery = false) =>
            new ConductorBatchLoop(utcNow: () => Clock.UtcNow, workspace: durableRecovery ? _workspace : null).Run(Kernel, driver,
                ConductorAutonomyPolicy.Conservative, Path.Combine(_root, "stop"),
                maxIterations: ticks, watchInterval: TimeSpan.FromMilliseconds(1), keepAliveWhenIdle: true,
                onlyGoalId: durableRecovery ? _goalId.Value : null,
                checkpointGoalTick: durableRecovery ? Checkpoint : null,
                onTick: onTick, sleepFunc: _ =>
                {
                    afterSleep?.Invoke();
                    return false;
                });

        private IReadOnlyList<GoalSnapshotCheckpointResult> Checkpoint(
            AgentOrchestratorKernel kernel, IReadOnlyCollection<GoalId> goalIds)
        {
            Repository.SaveAsync(kernel).GetAwaiter().GetResult();
            return goalIds.Select(id => new GoalSnapshotCheckpointResult(
                id.Value, GoalSnapshotCheckpointDisposition.Durable, null, "state", _workspace.SqliteStatePath,
                "fixture-checkpoint")).ToArray();
        }

        private Process StartGatedProcess(ProcessStartInfo original)
        {
            Assert.Null(Process);
            var start = new ProcessStartInfo(WorkerShell.Executable)
            {
                WorkingDirectory = original.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.Environment.Clear();
            foreach (var name in new[] { "SystemRoot", "WINDIR", "PATH", "TEMP", "TMP" })
                if (Environment.GetEnvironmentVariable(name) is { } value)
                    start.Environment[name] = value;
            foreach (var argument in WorkerShell.BaseArguments())
                start.ArgumentList.Add(argument);
            start.ArgumentList.Add("$null = [Console]::ReadLine()");
            var process = System.Diagnostics.Process.Start(start) ??
                throw new InvalidOperationException("Fixture process did not start.");
            Process = process;
            _stdout = process.StandardOutput.ReadToEndAsync();
            _stderr = process.StandardError.ReadToEndAsync();
            return process;
        }

        public void Dispose()
        {
            using var process = Process;
            if (process is not null && !process.HasExited)
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(5_000))
                {
                    process.Kill();
                    throw new TimeoutException("The fixture process did not exit after stdin was closed.");
                }
            }
            _stdout?.GetAwaiter().GetResult();
            _stderr?.GetAwaiter().GetResult();
        }
    }

    private sealed class MutableClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
    }
}
