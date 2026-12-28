using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: every repository, worktree and process artifact is owned by this fixture;
// process liveness/termination and time are injected, and no worker is spawned.
internal sealed class FailedRoundCheckpointFixture : WorkerDispatchTestSupport, IDisposable
{
    private readonly string _root;
    internal string Repository { get; }
    internal string Worktree { get; }
    internal string StateDatabase => Path.Combine(_root, "state.db");
    internal AgentOrchestratorKernel Kernel { get; }
    internal Goal Goal { get; }
    internal TaskSpec Worker { get; }
    internal TaskProcessRecord Process { get; }
    internal DateTimeOffset DispatchedAt { get; }
    internal BackgroundDispatchRunner Runner { get; }
    internal IClock Clock { get; }

    internal FailedRoundCheckpointFixture(AgentRole role = AgentRole.Developer, bool lowIntegrity = false)
    {
        _root = Path.Combine(Path.GetTempPath(), $"failed-round-{Guid.NewGuid():N}");
        Repository = Path.Combine(_root, "repository");
        Directory.CreateDirectory(Repository);
        FailedRoundCheckpointRepositoryTemplate.CopyTo(Repository, Path.Combine(_root, "no-hooks"));
        DispatchedAt = FailedRoundCheckpointRepositoryTemplate.PinnedCommitDate.AddSeconds(1);
        var clock = new TestClock(DispatchedAt.AddMinutes(1));
        Clock = clock;
        Kernel = new AgentOrchestratorKernel(clock);
        Worker = new TaskSpec(TaskId.New(), "Preserve failed edits", role);
        Goal = Kernel.CreateGoal("Failed-round checkpoint", [Worker]);
        Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
        Worktree = GoalWorktrees.Ensure(Repository, Goal.Id);
        Assert.Empty(Git(Worktree, "status", "--short"));
        var head = Git(Worktree, "rev-parse", "HEAD");
        Kernel.RecordTaskDispatch(Goal.Id, Worker.Id,
            new TaskDispatchRecord("codex-cli", "worker command", Worktree, DispatchedAt,
                BaseCommit: head, WorktreeHeadSha: head, SandboxLowIntegrity: lowIntegrity));
        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        Process = new TaskProcessRecord(999999, "worker command", Worktree,
            Path.Combine(logs, "out.log"), Path.Combine(logs, "err.log"), Path.Combine(logs, "exit.txt"),
            DispatchedAt, null, null);
        Kernel.RecordTaskProcessStarted(Goal.Id, Worker.Id, Process);
        Runner = new BackgroundDispatchRunner(clock, isStillRunning: _ => false,
            tryKillOwnedProcess: _ => false, findBuildDaemons: _ => [], tryKillBuildDaemon: _ => false,
            resolveWorkerBuildReceiptPath: _ => Path.Combine(_root, "absent-build-receipt.json"));
    }

    internal FailedRoundCheckpointFixture(Action<string> writeAdditionalBuildEdits)
    {
        var build = new WorkerBuildApplicabilityFixture();
        _root = build.Build.Root;
        Repository = _root;
        Worktree = build.Root;
        var exclude = Path.GetFullPath(Git(Worktree, "rev-parse", "--git-path", "info/exclude"), Worktree);
        File.AppendAllText(exclude, "\n/.orchestrator-context/\n");
        writeAdditionalBuildEdits(Worktree);
        build.SetInvocations(build.Invocation("00000001", WorkerBuildOutcome.CompilerFailure));
        Clock = build.Build.Clock;
        Kernel = build.Build.Kernel;
        Goal = build.Build.Goal;
        Worker = build.Task;
        Process = Worker.LastProcess!;
        DispatchedAt = Worker.LastDispatch!.DispatchedAt;
        Runner = build.Runner();
    }

    internal string DispatchId => BackgroundDispatchRunner.BuildDispatchId(
        Goal.Id, Worker.Id, Worker.DispatchHistory[^1]);

    internal void WriteEdits()
    {
        File.WriteAllText(Path.Combine(Worktree, "seed.txt"), "modified tracked content");
        File.WriteAllText(Path.Combine(Worktree, "new-untracked.txt"), "new untracked content");
    }

    internal void Complete(int exitCode = 1, string output = "", string error = "worker failed")
    {
        File.WriteAllText(Process.StandardOutputPath, output);
        File.WriteAllText(Process.StandardErrorPath, error);
        File.WriteAllText(Process.ExitCodePath, exitCode.ToString());
        WriteHeartbeat(Process, DispatchedAt.AddMinutes(1), DispatchedAt.AddMinutes(1), "completed",
            new FileInfo(Process.StandardOutputPath).Length, new FileInfo(Process.StandardErrorPath).Length,
            childPid: null, exitFileExists: true);
        Runner.RefreshLatestProcess(Kernel, Goal.Id, Worker.Id);
    }

    internal void Retry() => Kernel.RetryTask(Goal.Id, Worker.Id, "Resume preserved edits.",
        RetryCause.EnvironmentApparatusFailure);

    internal ConductorDriver Driver(Action<Goal> onDispatch, Action<string>? onEscalation = null,
        DispatchWorktreeCommitter? committer = null) => new(
        getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true), getRunningPaidWorkerCount: () => 0,
        createWorkspace: _ => "unused",
        dispatchAndStart: goal => { onDispatch(goal); return DispatchStartOutcome.Started(); },
        startRecordedDispatches: null, buildServerShutdown: null,
        runAcceptanceVerification: _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
        runAdvisorySemanticAcceptance: null, retryTask: null, recordTaskNote: null,
        recordCriterionRetryFeedback: null, clearCriterionRetryFeedback: null,
        rebaseOntoMain: _ => new GoalWorktreeRebaseResult(GoalWorktreeRebaseStatus.AlreadyFastForwardable,
            GoalWorktrees.BranchName(Goal.Id), "current", [], null),
        land: (goal, _) => new LandingResult(goal.Id.Value, goal.Id.Value[..8], new LandingDecision.Promote(),
            LandingExecutor.IntegrationBranchName, MainAdvanced: true, "landed"),
        afterSuccessfulLanding: null, record: _ => { },
        cleanup: _ => new GoalWorktreeRemoveResult("clean", null, [], null),
        writeEscalation: (_, _, reason) => onEscalation?.Invoke(reason), classifyChangeRisk: _ => null,
        integrateMainBeforeDeveloperDispatch:
            new FailedRoundCheckpointPreDispatch(Kernel, Repository, TrunkBranchName.Default, committer).IntegrateMainBeforeDeveloperDispatch);

    internal static string Git(string path, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunGitProbe(path, arguments);
        Assert.Equal(0, result.ExitCode);
        return result.StandardOutput.Trim();
    }

    internal void CompleteRetry(string output, int exitCode, Action edit, bool compilerFailure = false,
        bool missingSetup = false, bool separateExitRefresh = false)
    {
        var head = Git(Worktree, "rev-parse", "HEAD");
        var at = DateTimeOffset.Parse(Git(Worktree, "show", "-s", "--format=%cI", head),
            System.Globalization.CultureInfo.InvariantCulture);
        at = at.AddMinutes(18);
        Assert.Equal("", Git(Worktree, "log", "-1", "--format=%H", $"--since={at:O}"));
        Kernel.RecordTaskDispatch(Goal.Id, Worker.Id,
            new TaskDispatchRecord("codex-cli", "worker command", Worktree, at,
                BaseCommit: head, WorktreeHeadSha: head, SandboxLowIntegrity: compilerFailure,
                DirtyStateHash: DispatchWorktreeCommitter.ComputeDirtyStateHash("")));
        var logs = Directory.CreateDirectory(Path.Combine(_root, $"round-{Worker.DispatchHistory.Count}")).FullName;
        var process = Process with
        {
            StartedAt = at,
            StandardOutputPath = Path.Combine(logs, "out.log"),
            StandardErrorPath = Path.Combine(logs, "err.log"),
            ExitCodePath = Path.Combine(logs, "exit.txt"),
            ChildExitRecordPath = compilerFailure ? Path.Combine(logs, "child-exit.json") : null
        };
        Kernel.RecordTaskProcessStarted(Goal.Id, Worker.Id, process);
        if (compilerFailure && !missingSetup)
        {
            OrchestratorWorktreeGitExclude.Apply(Worktree);
            var sandbox = Directory.CreateDirectory(Path.Combine(Worktree, ".mcg-sandbox"));
            File.WriteAllText(Path.Combine(sandbox.FullName, DispatchProcessHost.LowIntegritySetupArtifactName), "{}");
            Assert.Empty(Git(Worktree, "status", "--short"));
        }
        edit();
        File.WriteAllText(process.StandardOutputPath, output);
        var stderr = compilerFailure ? """
            {"event":"sandbox-prep","phase":"receipt-hit"}
            {"event":"sandbox-prep","phase":"launch-preflight"}
            Reading prompt from stdin...
            WARNING: This thread is configured to ask a human for approval. codex exec runs non-interactively and immediately rejects approval requests it receives.
            """ : "";
        File.WriteAllText(process.StandardErrorPath, stderr);
        File.WriteAllText(process.ExitCodePath, exitCode.ToString());
        var end = at.AddMinutes(1);
        if (process.ChildExitRecordPath is { } childExit)
            File.WriteAllText(childExit, System.Text.Json.JsonSerializer.Serialize(
                new DispatchProcessHost.DispatchChildExitRecord(888888, 0, end, WorkerIntegrity:
                    new DispatchProcessHost.WorkerExecutionIntegrityObservation(
                        Worker.Id.Value, at, head, Worker.LastDispatch!.DirtyStateHash,
                        new SpawnProcessIdentity(777777, at.AddSeconds(1), "pwsh.exe"), at.AddSeconds(2), true,
                        "Native execution token query confirmed S-1-16-4096 on the live owned worker handle.", 888888)), System.Text.Json.JsonSerializerOptions.Web));
        WriteHeartbeat(process, end, end, "completed", new FileInfo(process.StandardOutputPath).Length,
            new FileInfo(process.StandardErrorPath).Length, childPid: compilerFailure ? 888888 : null, exitFileExists: true);
        var verificationAt = end;
        if (separateExitRefresh)
        {
            // Model an attached build under reconciliation. A reported worker compiler
            // failure by itself short-circuits creation of a new completion build.
            var pending = new CompletionBuildEvidenceOperation(
                "retry-build", Goal.Id.Value, Worker.Id.Value, at, DispatchId, Worktree, "digest",
                ["src/Feature/Feature.csproj"], process with { CompletedAt = end, ExitCode = exitCode },
                end.AddMinutes(5), CompletionBuildEvidencePhase.Pending, StateDatabase, Worktree,
                Path.Combine(logs, "result.json"), 123, end);
            Kernel.RecordCompletionBuildEvidence(Goal.Id, Worker.Id, pending);
            Runner.RefreshLatestProcess(Kernel, Goal.Id, Worker.Id);
            Assert.True(Worker.CompletionBuildEvidence!.IsPending);
            Assert.Equal(0, Worker.LastProcess!.ExitCode);
            Assert.True(DispatchProcessCompletionState.IsExitedWithoutAppliedCompletion(Worker, Worker.LastProcess!));
            Assert.Null(Worker.LastDispatch!.FailedRoundCheckpointReceipt);
            verificationAt = end.AddSeconds(68);
            Kernel.RecordCompletionBuildEvidence(Goal.Id, Worker.Id, pending with
            {
                Phase = CompletionBuildEvidencePhase.CompilerFailure,
                Diagnostic = "Managed build compiler exit 1"
            });
        }
        var runner = new BackgroundDispatchRunner(new TestClock(verificationAt), isStillRunning: _ => false,
            tryKillOwnedProcess: _ => false, findBuildDaemons: _ => [], tryKillBuildDaemon: _ => false,
            resolveWorkerBuildReceiptPath: _ => Path.Combine(_root, "absent-build-receipt.json"));
        runner.RefreshLatestProcess(Kernel, Goal.Id, Worker.Id);
        if (separateExitRefresh)
            Assert.True(Worker.CompletionBuildEvidence!.Applied);
    }

    public void Dispose()
    {
        Git(Repository, "worktree", "remove", "--force", Worktree);
        // _root is the exact unique temporary directory allocated by this fixture.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }
}
