using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: every host, kernel synchronization object and artifact belongs to the case root.
public sealed class DispatchProcessHostIntentAdmissionTests(Xunit.ITestOutputHelper output)
{
    [Xunit.Fact]
    public async Task ReleasedGate_LateEnqueue_SuppressesActualChildLaunch()
    {
        var root = CreateRoot();
        using var reached = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        Task<int>? host = null;
        try
        {
            var store = new SqliteOperatorIntentStore(Path.Combine(root, "intents.db"), root);
            var reference = store.CaptureAdmission("goal", "task");
            var parameters = Parameters(root, reference);
            File.WriteAllText(parameters.StartGatePath!, "go");
            host = Task.Run(() => DispatchProcessHost.RunWithHeartbeatHooksForTests(parameters,
                new DispatchProcessHost.HeartbeatTestHooks { BeforeTaskIntentAdmission = start =>
                {
                    ConfigureProbeEnvironment(start);
                    reached.Set();
                    if (!resume.Wait(TimeSpan.FromSeconds(120))) throw new TimeoutException("Intent enqueue was not released at final child admission.");
                }}));
            Xunit.Assert.True(reached.Wait(TimeSpan.FromSeconds(120)), "Host did not reach final child admission after gate release.");
            var intent = await store.EnqueueAsync(Intent());
            resume.Set();
            Xunit.Assert.Equal(TaskIntentAdmission.SuppressedExitCode, await host.WaitAsync(TimeSpan.FromSeconds(120)));
            Xunit.Assert.False(File.Exists(Path.Combine(root, "child-started")));
            var receipt = store.GetSuppression(parameters.StdoutPath);
            Xunit.Assert.NotNull(receipt);
            Xunit.Assert.Equal(intent.Id, receipt.IntentId);
            Xunit.Assert.Equal("goal", receipt.GoalId);
            Xunit.Assert.Equal("task", receipt.TaskId);
            Xunit.Assert.Equal(0, receipt.PreparedVersion);
            Xunit.Assert.Equal(1, receipt.TaskVersion);
        }
        finally
        {
            resume.Set();
            if (host is not null) await host.WaitAsync(TimeSpan.FromSeconds(120));
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData("goal", "other-task")]
    [Xunit.InlineData("other-goal", "task")]
    public async Task UnrelatedHold_ActualHost_StartsProbe(string goal, string task)
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteOperatorIntentStore(Path.Combine(root, "intents.db"), root);
            await store.EnqueueAsync(Intent());
            var parameters = Parameters(root, store.CaptureAdmission(goal, task));
            File.WriteAllText(parameters.StartGatePath!, "go");
            var path = Path.Combine(root, "parameters.json");
            DispatchProcessHost.WriteParameters(path, parameters);
            var read = DispatchProcessHost.ReadParameters(path);
            Xunit.Assert.Equal(parameters.TaskIntentAdmission, read.TaskIntentAdmission);
            Xunit.Assert.Equal(0, RunProbe(read, store));
            Xunit.Assert.Equal("started", File.ReadAllText(Path.Combine(root, "child-started")));
            Xunit.Assert.Null(store.GetSuppression(parameters.StdoutPath));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Xunit.Fact]
    public void LaunchWins_EnqueueAfterAcknowledgement_PreservesActualStart()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteOperatorIntentStore(Path.Combine(root, "intents.db"), root);
            var parameters = Parameters(root, store.CaptureAdmission("goal", "task"));
            File.WriteAllText(parameters.StartGatePath!, "go");
            OperatorIntentRecord? persisted = null;
            var exit = DispatchProcessHost.RunWithHeartbeatHooksForTests(parameters,
                new DispatchProcessHost.HeartbeatTestHooks
                {
                    BeforeTaskIntentAdmission = ConfigureProbeEnvironment,
                    AfterTaskIntentAdmission = worker =>
                    {
                        Xunit.Assert.True(store.HasLaunch(parameters.StdoutPath));
                        Xunit.Assert.False(worker.HasExited); // probe is gated on its still-open stdin
                        persisted = store.EnqueueAsync(Intent()).GetAwaiter().GetResult();
                    }
                });
            RecordProbeOutcome(parameters, store, exit);
            Xunit.Assert.Equal(0, exit);
            Xunit.Assert.NotNull(persisted);
            Xunit.Assert.Equal("started", File.ReadAllText(Path.Combine(root, "child-started")));
            Xunit.Assert.Null(store.GetSuppression(parameters.StdoutPath));
            Xunit.Assert.Contains("task", store.ListHeldTaskIds("goal"));
            Xunit.Assert.Equal(1, store.CaptureAdmission("goal", "task").Version);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Xunit.Fact]
    public async Task RejectedTargetIntent_FreshPreparation_StartsActualProbe()
    {
        var root = CreateRoot();
        try
        {
            var store = new SqliteOperatorIntentStore(Path.Combine(root, "intents.db"), root);
            var intent = await store.EnqueueAsync(Intent());
            await store.ClaimNextAsync("goal", "owner");
            await store.CompleteAsync(intent.Id, "owner", OperatorIntentStatus.Rejected, "stale precondition", DateTimeOffset.UtcNow);
            var at = DateTimeOffset.UtcNow;
            store.BindPreparedAdmission(store.CaptureAdmission("goal", "task"), at);
            var parameters = Parameters(root, store.GetPreparedAdmission("goal", "task", at));
            var path = Path.Combine(root, "parameters.json");
            DispatchProcessHost.WriteParameters(path, parameters);
            var read = DispatchProcessHost.ReadParameters(path);
            Xunit.Assert.Equal(parameters.TaskIntentAdmission, read.TaskIntentAdmission);
            File.WriteAllText(parameters.StartGatePath!, "go");
            Xunit.Assert.Equal(0, RunProbe(read, store));
            Xunit.Assert.Equal("started", File.ReadAllText(Path.Combine(root, "child-started")));
            Xunit.Assert.True(store.HasLaunch(parameters.StdoutPath));
            Xunit.Assert.Null(store.GetSuppression(parameters.StdoutPath));
            Xunit.Assert.Empty(store.ListHeldTaskIds("goal"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Xunit.Fact]
    public Task RouteIntentDuringAutoRouteLaunch_Rejected_ResumesDispatchWithOneWithdrawalEvent() =>
        RunRouteDuringAutoRouteLaunch(reject: true);

    [Xunit.Fact]
    public Task RouteIntentDuringAutoRouteLaunch_Applied_StartsOneDeveloperWithRouteFeedback() =>
        RunRouteDuringAutoRouteLaunch(reject: false);

    [Xunit.Fact]
    public Task RejectedRoute_WithdrawalAppendFailure_ReplaysOriginalLaunchOnNextTick() =>
        RunRouteDuringAutoRouteLaunch(reject: true, failFirstPublication: true);

    private async Task RunRouteDuringAutoRouteLaunch(bool reject, bool failFirstPublication = false)
    {
        const string routeText = "Apply the operator route correction.";
        const string expiredOutcome = "Rejected: task-intent-admission-expired bound=task-changed.";
        var root = CreateRoot();
        var hosts = new List<(Process Process, ConductorSupervisorProcessIdentity? Identity, Task<string> Stdout,
            Task<string> Stderr, DispatchProcessHost.DispatchRunParameters Parameters)>();
        var pipeName = $"mcg-route-{Guid.NewGuid():N}";
        var workerGate = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        Exception? scenarioFailure = null;
        try
        {
            MainBranchGitRepositoryTemplate.CopyTo(root, includeSkillCatalog: true);
            var kernel = new AgentOrchestratorKernel();
            AgentDefinition[] agents = [new(new AgentId("worker"), "Worker", AgentRole.Developer,
                new ModelProfile("OpenAI", AgentCatalog.OpenAiSubscriptionModelAlias, ModelCapability.Text, SubscriptionMode.ApiKey, "medium"),
                ExecutionPolicy: AgentExecutionPolicy.SubscriptionOnly,
                Subscription: new SubscriptionLaunchProfile("codex-cli", AgentCatalog.OpenAiSubscriptionModelAlias, "low"))];
            var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, agents, "Resume an auto-routed Developer");
            var goalId = goal.Id;
            var taskId = goal.Tasks.Single().Id;
            var worktree = GoalWorktrees.Ensure(root, goalId);
            kernel.SetGoalRefinedSpec(goalId, new RefinedSpec("Resume the Developer", ["Apply the route and verify it."],
                VerificationClass.TestVerifiable, [], []));
            kernel.ReportTaskProgress(goalId, taskId, WorkTaskStatus.Failed, "An automatic retry is available.");
            kernel.RetryTaskAutomatically(goalId, taskId, "Apply the automatic correction.", RetryCause.NewSourceFinding);

            var workspace = OrchestratorWorkspace.ForDirectory(root, root);
            var repository = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
            var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
            var events = new SqliteRunEventStore(workspace.RunEventStorePath);
            var coordinator = new OperatorIntentCoordinator(store, decisions: CollaborationItemStore.ForDirectory(root),
                goalStateVersionResolver: _ => 1, evidenceResolver: new AdjudicationEvidenceResolver(root));
            await repository.SaveAsync(kernel);
            if (failFirstPublication)
                ExecuteEventSql("""
                    CREATE TRIGGER refuse_withdrawal BEFORE INSERT ON run_events
                    WHEN NEW.operation = 'suppression-withdrawn'
                    BEGIN SELECT RAISE(ABORT, 'forced withdrawal append failure'); END;
                    """);

            OperatorIntentRecord? intent = null;
            TaskIntentSuppressionReceipt? denial = null;
            var runningWorkerId = 0;
            int? terminalTick = null;
            int? resumedTick = null;
            int? refreshOutcomeCount = null;
            string? firstEventId = null;
            var emptyBatchDiagnostics = new List<string>();
            var tickProgress = new List<string>();
            var operations = new GoalDispatchOperations(resolveHome: _ => OrchestratorHome.ForInstallRoot(root));
            var runner = new BackgroundDispatchRunner(launchGate: TestDispatchLaunchGates.AllowAll,
                disableProcessStart: false, startProcess: StartProbeHost);
            var profiles = new WorkerProfileCatalog([
                new WorkerProfile("codex-cli", "fake-worker --model {subscriptionModelName} -c model_reasoning_effort={subscriptionReasoningEffort} --sandbox {sandboxMode} --cd {workingDirectory}")]);
            var driver = ConductorDriverTests.MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getRunningCount: () => kernel.GetGoal(goalId).Tasks.Count(task => task.LastProcess is { IsRunning: true }),
                dispatchAndStart: current =>
                {
                    var result = operations.StartSubscriptionReadyTasks(kernel, workspace, current, agents, profiles,
                        checkpointBeforeWorkerStart: (active, _, _, _) => repository.SaveAsync(active).GetAwaiter().GetResult(),
                        runner: runner, sandboxOptions: new WorkerSandboxOptions(false,
                            WorkerSandboxOptions.DefaultAccount, WorkerSandboxOptions.DefaultCredentialTarget),
                        commandExists: _ => true, claudeAuthProbe: DispatcherProviderProbeFakes.SignedInClaudeCli);
                    if (result.Processes.Tasks.Count > 0)
                        return DispatchStartOutcome.Started(result.Processes.Tasks);

                    var blocked = string.Join("\n", result.BlockedDiagnostics.Select(item => item.ToLine()));
                    var failures = string.Join("\n", (result.Processes.StartFailures ?? []).Select(item => item.Reason));
                    var refusals = string.Join("\n", (result.Processes.StartRefusals ?? []).Select(item => item.Reason));
                    emptyBatchDiagnostics.Add($"BlockedDiagnostics:\n{OrNone(blocked)}\n" +
                        $"StartFailures:\n{OrNone(failures)}\nStartRefusals:\n{OrNone(refusals)}");
                    return DispatchStartOutcome.EmptyBatch(blocked);
                });
            var loop = new ConductorBatchLoop(operatorIntents: coordinator,
                prepareOperatorIntentTarget: (active, target, skip) =>
                {
                    Xunit.Assert.False(skip);
                    var refreshed = operations.RefreshDispatches(active, active.GetGoal(target), runner);
                    var outcomes = refreshed.RefreshOutcomes ?? [];
                    refreshOutcomeCount = outcomes.Count;
                    if (outcomes.Count != 1)
                        return false;

                    denial = outcomes[0].IntentSuppression;
                    Xunit.Assert.NotNull(denial);
                    Xunit.Assert.Null(active.GetTask(goalId, taskId).LastDispatch);
                    return true;
                },
                refreshGoalDispatchesBeforeAdvance: (active, current) => operations.RefreshDispatches(active, current, runner));

            var summary = await Task.Run(() => loop.Run(kernel, driver, ConductorAutonomyPolicy.Permissive, Path.Combine(root, "stop"),
                maxIterations: failFirstPublication ? 4 : 3, sleepFunc: _ => false, keepAliveWhenIdle: true,
                persistGoalTick: (active, _) => repository.SaveAsync(active).GetAwaiter().GetResult(),
                onTick: tick =>
                {
                    tickProgress.Add($"Tick {tick.Tick} ProgressLines:\n{OrNone(string.Join("\n", tick.ProgressLines ?? []))}");
                    if (refreshOutcomeCount is { } count && count != 1)
                        Xunit.Assert.Fail(DescribeFailure($"Expected one RefreshOutcomes entry, found {count}."));

                    if (tick.Tick == 1)
                    {
                        Xunit.Assert.True(hosts.Count == 1,
                            DescribeFailure($"Expected one initial dispatch probe host, found {hosts.Count}."));
                        var initial = hosts[0];
                        WaitForProbeEventAsync(initial.Process.WaitForExitAsync(), "initial dispatch probe host exit")
                            .GetAwaiter().GetResult();
                        RecordProbeOutcome(initial.Parameters, store, initial.Process.ExitCode);
                        Xunit.Assert.NotNull(intent);
                        Xunit.Assert.Equal(TaskIntentAdmission.SuppressedExitCode, initial.Process.ExitCode);
                        Xunit.Assert.False(store.HasLaunch(initial.Parameters.StdoutPath));
                        Xunit.Assert.Equal(intent.Id, store.GetSuppression(initial.Parameters.StdoutPath)?.IntentId);
                        Xunit.Assert.Empty(ReadWithdrawals());
                        return;
                    }

                    var completed = store.GetAsync(intent!.Id).GetAwaiter().GetResult();
                    if (completed?.Status == (reject ? OperatorIntentStatus.Rejected : OperatorIntentStatus.Applied))
                        terminalTick ??= tick.Tick;
                    if (hosts.Count < 2) return;
                    AssertTwoProbeHosts();
                    Xunit.Assert.NotNull(terminalTick);
                    if (resumedTick is null)
                    {
                        resumedTick = tick.Tick;
                        WaitForProbeEventAsync(workerGate.WaitForConnectionAsync(), "resumed worker pipe connection")
                            .GetAwaiter().GetResult();
                        var receipt = new byte[sizeof(int) + 1];
                        WaitForProbeEventAsync(workerGate.ReadExactlyAsync(receipt.AsMemory()).AsTask(),
                            "resumed worker launch receipt").GetAwaiter().GetResult();
                        runningWorkerId = BitConverter.ToInt32(receipt);
                        if (!reject)
                            Xunit.Assert.Equal(1, receipt[sizeof(int)]);
                        if (failFirstPublication)
                        {
                            Xunit.Assert.Empty(ReadWithdrawals());
                            ExecuteEventSql("DROP TRIGGER refuse_withdrawal");
                        }
                    }
                    using var worker = Process.GetProcessById(runningWorkerId);
                    Xunit.Assert.False(worker.HasExited);
                    var running = Xunit.Assert.Single(kernel.GetGoal(goalId).Tasks.Where(candidate =>
                        candidate.RequiredRole == AgentRole.Developer && candidate.Status == WorkTaskStatus.Running &&
                        candidate.LastProcess is { IsRunning: true }));
                    Xunit.Assert.Equal(taskId, running.Id);
                    Xunit.Assert.Equal(hosts[1].Process.Id, running.LastProcess!.ProcessId);
                    Xunit.Assert.True(store.HasLaunch(hosts[1].Parameters.StdoutPath));
                    if (!reject)
                        Xunit.Assert.Equal(routeText, running.AcceptedRetryFeedback?.Message);

                    if (reject && (!failFirstPublication || tick.Tick > resumedTick.Value))
                    {
                        var recorded = Xunit.Assert.Single(ReadWithdrawals());
                        firstEventId ??= recorded.EventId;
                        Xunit.Assert.Equal(firstEventId, recorded.EventId);
                    }
                }));

            AssertTwoProbeHosts();
            Xunit.Assert.Equal(failFirstPublication ? 4 : 3, summary.Ticks);
            Xunit.Assert.NotNull(terminalTick);
            Xunit.Assert.NotNull(resumedTick);
            Xunit.Assert.InRange(resumedTick.Value, terminalTick.Value, terminalTick.Value + 1);
            Xunit.Assert.NotNull(denial);
            Xunit.Assert.Equal(intent!.Id, denial.IntentId);
            Xunit.Assert.Equal("pending-task-intent", denial.Reason);
            Xunit.Assert.Equal(denial, store.GetSuppression(hosts[0].Parameters.StdoutPath));
            if (!reject)
            {
                var old = hosts[0].Parameters;
                var suppressed = Xunit.Assert.Throws<TaskIntentDispatchSuppressedException>(() =>
                    TaskIntentAdmission.Launch(old.TaskIntentAdmission!, old.StdoutPath,
                        () => throw new InvalidOperationException("Applied route admitted the refused dispatch.")));
                Xunit.Assert.Equal(denial, suppressed.Receipt);
                Xunit.Assert.Empty(ReadWithdrawals());
                return;
            }

            Xunit.Assert.Equal(expiredOutcome, (await store.GetAsync(intent.Id))?.Outcome);
            var withdrawal = Xunit.Assert.Single(ReadWithdrawals());
            Xunit.Assert.Equal(firstEventId, withdrawal.EventId);
            Xunit.Assert.Equal("Rejected", withdrawal.Status);
            using var document = JsonDocument.Parse(withdrawal.PayloadJson!);
            var payload = document.RootElement;
            Xunit.Assert.Equal(goalId.Value, payload.GetProperty("GoalId").GetString());
            Xunit.Assert.Equal(taskId.Value, payload.GetProperty("TaskId").GetString());
            Xunit.Assert.Equal(intent.Id, payload.GetProperty("IntentId").GetString());
            Xunit.Assert.Equal(expiredOutcome, payload.GetProperty("IntentOutcome").GetString());
            Xunit.Assert.Equal(hosts[0].Parameters.StdoutPath, payload.GetProperty("SuppressedDecisionKey").GetString());
            Xunit.Assert.Equal(hosts[1].Parameters.StdoutPath, payload.GetProperty("ResumedDecisionKey").GetString());
            Xunit.Assert.Equal(hosts[1].Parameters.TaskIntentAdmission!.DispatchedAt,
                payload.GetProperty("ResumedDispatchedAt").GetDateTimeOffset());
            Xunit.Assert.Equal(runningWorkerId, payload.GetProperty("ProcessId").GetInt32());

            Process StartProbeHost(ProcessStartInfo start)
            {
                Xunit.Assert.Equal(worktree, start.WorkingDirectory);
                var path = start.ArgumentList.Last();
                var parameters = DispatchProcessHost.ReadParameters(path) with
                {
                    Command = "$prompt = [Console]::In.ReadToEnd(); " +
                        $"$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', '{pipeName}', [IO.Pipes.PipeDirection]::InOut); " +
                        "$pipe.Connect(); $writer = [IO.BinaryWriter]::new($pipe); $writer.Write([int]$PID); " +
                        $"$writer.Write($prompt.Contains('{routeText}')); $writer.Flush(); " +
                        "$null = $pipe.ReadByte(); $pipe.Dispose()",
                    MandatoryContextFiles = null
                };
                DispatchProcessHost.WriteParameters(path, parameters);
                ConfigureProbeEnvironment(start);
                start.Environment[DispatchProcessHost.StartGatePathVariable] = parameters.StartGatePath!;
                var probe = StartRedirectedProbeHost(start, parameters);
                hosts.Add(probe);
                Xunit.Assert.NotNull(probe.Identity);
                if (hosts.Count == 1)
                {
                    // The runner releases the native gate after this callback, once it has recorded the supervisor.
                    Xunit.Assert.False(File.Exists(parameters.StartGatePath));
                    var task = kernel.GetTask(goalId, taskId);
                    Xunit.Assert.Equal(WorkTaskStatus.Running, task.Status);
                    Xunit.Assert.Equal(RetryCause.NewSourceFinding, task.PendingRetryCause);
                    var routePayload = new AdjudicateOperatorIntentPayload("route", routeText, ["receipt-1"],
                        ExpectedGoalStateVersion: 1, WorkingDirectory: root, Cause: nameof(RetryCause.NewTestFinding));
                    var id = Guid.NewGuid().ToString("N");
                    intent = store.EnqueueAsync(new OperatorIntentRecord(id, id, OperatorIntentVerbs.Adjudicate,
                        goalId.Value, taskId.Value, JsonSerializer.Serialize(routePayload, JsonSerializerOptions.Web),
                        [], "operator", "cli", "local-process", DateTimeOffset.UtcNow,
                        SubmittedTaskStatus: reject ? task.Status.ToString() : nameof(WorkTaskStatus.Assigned),
                        SubmittedTaskAttempt: reject ? TaskIntentAdmissionLimits.AttemptKey(task.LastDispatch!.DispatchedAt) : null))
                        .GetAwaiter().GetResult();
                }
                return probe.Process;
            }

            void AssertTwoProbeHosts() => Xunit.Assert.True(hosts.Count == 2,
                DescribeFailure($"Expected two dispatch probe hosts, found {hosts.Count}."));

            string DescribeFailure(string message) => $"{message}\n" +
                $"EmptyBatch diagnostics:\n{OrNone(string.Join("\n", emptyBatchDiagnostics))}\n" +
                $"Conductor tick progress:\n{OrNone(string.Join("\n", tickProgress))}";

            static string OrNone(string value) => string.IsNullOrWhiteSpace(value) ? "<none>" : value;

            RunEventRecord[] ReadWithdrawals() => events.ReadSinceAsync(goalId: goalId.Value).GetAwaiter().GetResult()
                .Where(evt => evt.EventType == "task-intent.dispatch" && evt.Operation == "suppression-withdrawn").ToArray();

            void ExecuteEventSql(string sql)
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = workspace.RunEventStorePath, Pooling = false }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
        }
        catch (Exception error)
        {
            scenarioFailure = error;
            throw;
        }
        finally
        {
            var workerConnected = workerGate.IsConnected;
            workerGate.Dispose();
            try
            {
                await Task.WhenAll(hosts.Select(probe => FinishProbeHostAsync(
                    probe.Process, probe.Identity, probe.Stdout, probe.Stderr, workerConnected)));
                SharedTestSupport.RemoveTempDirectory(root);
            }
            catch (Exception error) when (scenarioFailure is not null)
            {
                output.WriteLine($"Dispatch probe cleanup failed: {error}");
            }
        }
    }

    private async Task FinishProbeHostAsync(Process host, ConductorSupervisorProcessIdentity? identity,
        Task<string> stdout, Task<string> stderr, bool workerConnected)
    {
        try
        {
            // Closing the connected pipe lets the worker exit and the host write its terminal artifacts.
            if (!workerConnected && !host.HasExited)
                StopProbeHost();

            var exit = host.WaitForExitAsync();
            try
            {
                await WaitForProbeEventAsync(exit, $"dispatch probe host {host.Id} exit during cleanup");
            }
            catch (TestHangGuardExpiredException) when (workerConnected)
            {
                StopProbeHost();
                await WaitForProbeEventAsync(exit, $"dispatch probe host {host.Id} exit after stop");
            }
            await WaitForProbeEventAsync(Task.WhenAll(stdout, stderr), $"dispatch probe host {host.Id} output drain");
            output.WriteLine(await stdout);
            output.WriteLine(await stderr);
        }
        finally
        {
            WorkerProcessJobs.Release(host.Id);
            host.Dispose();
        }

        void StopProbeHost() => Xunit.Assert.True(host.HasExited || TestOwnedProcessStop.StopTreeIfSame(identity) || host.HasExited,
            $"Could not stop recorded dispatch probe host {host.Id}.");
    }

    private static async Task WaitForProbeEventAsync(Task pending, string operation)
    {
        await TestHangGuard.CompletesWithinAsync(pending, TestHangGuard.HangSafetyBound, operation);
        await pending;
    }

    private static (Process Process, ConductorSupervisorProcessIdentity? Identity, Task<string> Stdout,
        Task<string> Stderr, DispatchProcessHost.DispatchRunParameters Parameters) StartRedirectedProbeHost(
        ProcessStartInfo start, DispatchProcessHost.DispatchRunParameters parameters)
    {
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        var host = Process.Start(start) ?? throw new InvalidOperationException("Dispatch probe host did not start.");
        return (host, TestOwnedProcessStop.Identify(host), host.StandardOutput.ReadToEndAsync(),
            host.StandardError.ReadToEndAsync(), parameters);
    }

    [Xunit.Fact]
    public void MissingAdmissionAuthority_FailsBeforeActualChildLaunch()
    {
        var root = CreateRoot();
        try
        {
            var parameters = Parameters(root, new(Path.Combine(root, "missing.db"), "goal", "task", 0));
            File.WriteAllText(parameters.StartGatePath!, "go");
            var path = Path.Combine(root, "parameters.json");
            DispatchProcessHost.WriteParameters(path, parameters);
            Xunit.Assert.Equal(1, DispatchProcessHost.Run(path));
            Xunit.Assert.False(File.Exists(Path.Combine(root, "child-started")));
            Xunit.Assert.False(File.Exists(parameters.TaskIntentAdmission!.StorePath));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Xunit.Fact]
    public void SuspendedChild_ModuleIdentityUnavailable_RecordsActualKernelIdentity()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = CreateRoot();
        OwnedProcessGroup.SuspendedProcessStart? child = null;
        try
        {
            var store = new SqliteOperatorIntentStore(Path.Combine(root, "intents.db"), root);
            var reference = store.CaptureAdmission("goal", "task");
            var executablePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            var process = TaskIntentAdmission.Launch(reference, "suspended-child", () =>
            {
                child = OwnedProcessGroup.StartSuspended(new System.Diagnostics.ProcessStartInfo(executablePath)
                    { UseShellExecute = false, CreateNoWindow = true });
                // The initial thread cannot initialize the loader until Resume. This forces
                // the missing-module condition without depending on scheduling or machine load.
                string? modulePath = null;
                var moduleFailure = Xunit.Record.Exception(() => modulePath = child.Process.MainModule?.FileName);
                Xunit.Assert.True(moduleFailure is null or System.ComponentModel.Win32Exception,
                    "Module enumeration failed outside the controlled loader boundary: " + moduleFailure);
                Xunit.Assert.Null(modulePath);
                // The native launch returns a GetProcessById wrapper with no managed start info.
                // Identity recording must succeed without either loader metadata or launch hints.
                Xunit.Assert.Throws<InvalidOperationException>(() => child.Process.StartInfo);
                return child.Process;
            });
            var identity = child!.ReadLifecycleIdentity(process.Id);
            Xunit.Assert.Equal(ProcessInspectionStatus.Available, identity.Status);
            Xunit.Assert.False(process.HasExited);
            Xunit.Assert.True(store.HasLaunch("suspended-child"));
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    { DataSource = reference.StorePath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT process_id, process_started_at, process_path FROM task_intent_launches WHERE decision_key = 'suspended-child'";
            using var row = command.ExecuteReader();
            Xunit.Assert.True(row.Read());
            Xunit.Assert.Equal(process.Id, row.GetInt32(0));
            Xunit.Assert.Equal(identity.StartedAt!.Value.ToString("O"), row.GetString(1));
            Xunit.Assert.Equal(identity.ExecutablePath, row.GetString(2));
            Xunit.Assert.Equal(executablePath, row.GetString(2), ignoreCase: true);
            Xunit.Assert.Null(store.GetSuppression("suspended-child"));
        }
        finally
        {
            if (child is not null)
            {
                try
                {
                    // Close the kill-on-close job owned by StartSuspended, retaining the native
                    // process handle until its exit is observed. No PID is reopened for cleanup.
                    child.Group.Dispose();
                    Xunit.Assert.True(child.HasOwnedExitObservation);
                    Xunit.Assert.True(child.WaitForOwnedExit(TimeSpan.FromSeconds(120)), "Suspended child did not exit during cleanup.");
                }
                finally { child.Dispose(); }
            }
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData("unavailable")]
    [Xunit.InlineData("reader-throws")]
    [Xunit.InlineData("wrong-pid")]
    [Xunit.InlineData("missing-image")]
    [Xunit.InlineData("missing-start")]
    public void RequiredIdentityFailure_ReapsBeforeTeardown_PublishesFailedExit(string failure)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = CreateRoot();
        System.Diagnostics.Process? observedChild = null;
        try
        {
            var store = new SqliteOperatorIntentStore(Path.Combine(root, "intents.db"), root);
            var parameters = Parameters(root, store.CaptureAdmission("goal", "task"));
            File.WriteAllText(parameters.StartGatePath!, "go");
            var reads = 0;
            ProcessInspectionStatus? nativeStatus = null;
            var exitedBeforeTeardown = false;
            var exit = DispatchProcessHost.RunWithHeartbeatHooksForTests(parameters,
                new DispatchProcessHost.HeartbeatTestHooks
                {
                    BeforeTaskIntentAdmission = ConfigureProbeEnvironment,
                    ReadTaskIntentLaunchIdentity = process =>
                    {
                        reads++;
                        observedChild = System.Diagnostics.Process.GetProcessById(process.Id);
                        // Retain the exact process object after the host disposes its own handle.
                        var native = WindowsNativeProcessInspection.ReadLifecycleIdentity(process.Id, observedChild.SafeHandle);
                        nativeStatus = native.Status;
                        if (failure == "reader-throws") throw new InvalidOperationException("forced-identity-reader-failure");
                        var identity = failure == "unavailable" ? null : new SpawnProcessIdentity(
                            failure == "wrong-pid" ? -1 : process.Id,
                            failure == "missing-start" ? default : native.StartedAt!.Value,
                            failure == "missing-image" ? "" : native.ExecutablePath!);
                        return new(identity, 1, "forced-identity-" + failure);
                    },
                    TeardownPhase = phase =>
                    {
                        if (phase == "quiescing") exitedBeforeTeardown = observedChild?.HasExited == true;
                    }
                });
            RecordProbeOutcome(parameters, store, exit);
            Xunit.Assert.Equal(ProcessInspectionStatus.Available, nativeStatus);
            Xunit.Assert.Equal(1, reads);
            Xunit.Assert.Equal(1, exit);
            Xunit.Assert.True(exitedBeforeTeardown, "Unacknowledged child was still alive when host teardown began.");
            Xunit.Assert.True(DispatchExitArtifacts.TryRead(parameters.ExitCodePath, out var artifact));
            Xunit.Assert.Equal(1, artifact.ExitCode);
            Xunit.Assert.False(store.HasLaunch(parameters.StdoutPath));
            Xunit.Assert.Null(store.GetSuppression(parameters.StdoutPath));
            Xunit.Assert.False(File.Exists(Path.Combine(root, "child-started")));
            Xunit.Assert.Contains("forced-identity-", File.ReadAllText(parameters.StderrPath));
        }
        finally
        {
            observedChild?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    private int RunProbe(DispatchProcessHost.DispatchRunParameters parameters, SqliteOperatorIntentStore store)
    {
        var exit = DispatchProcessHost.RunWithHeartbeatHooksForTests(parameters,
            new DispatchProcessHost.HeartbeatTestHooks { BeforeTaskIntentAdmission = ConfigureProbeEnvironment });
        RecordProbeOutcome(parameters, store, exit);
        return exit;
    }

    private void RecordProbeOutcome(DispatchProcessHost.DispatchRunParameters parameters, SqliteOperatorIntentStore store, int exit)
    {
        // Emit before teardown: failed assertions retain this output in the managed TRX receipt.
        output.WriteLine($"host-exit={exit}; launch={store.HasLaunch(parameters.StdoutPath)}; suppression={JsonSerializer.Serialize(store.GetSuppression(parameters.StdoutPath))}");
        foreach (var path in new[] { parameters.ExitCodePath, parameters.StdoutPath, parameters.StderrPath })
            output.WriteLine($"{Path.GetFileName(path)}: {(File.Exists(path) ? File.ReadAllText(path) : "<missing>")}");
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-host-intent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
    private static void ConfigureProbeEnvironment(System.Diagnostics.ProcessStartInfo start)
    {
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "PATHEXT", "SystemRoot", "WINDIR", "COMSPEC", "TEMP", "TMP" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
    }
    private static OperatorIntentRecord Intent() => new(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"),
        OperatorIntentVerbs.Progress, "goal", "task", JsonSerializer.Serialize(new ProgressOperatorIntentPayload(WorkTaskStatus.Completed, "done")),
        [], "operator", "cli", "local-process", DateTimeOffset.UtcNow);
    private static DispatchProcessHost.DispatchRunParameters Parameters(string root, TaskIntentAdmissionReference reference) =>
        new("$null = [Console]::In.ReadToEnd(); [IO.File]::WriteAllText('" + Path.Combine(root, "child-started").Replace("'", "''") + "','started')", root,
            Path.Combine(root, "probe.out.log"), Path.Combine(root, "probe.err.log"), Path.Combine(root, "probe.exit.txt"),
            Path.Combine(root, "probe.heartbeat.json"), false, TaskIntentAdmission: reference, StartGatePath: Path.Combine(root, "start-gate"));
}
