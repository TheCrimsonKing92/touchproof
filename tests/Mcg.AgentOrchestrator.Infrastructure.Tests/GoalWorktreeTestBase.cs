using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;


public abstract class GoalWorktreeTestBase : HostCapacityBoundTestBase
{
    private static readonly Lazy<ImmutableArray<byte>> MigratedStateTemplate = new(CreateMigratedStateTemplate);
    private static readonly SeedRepositoryRootInitializer SeedRepositoryProcessRoot = new(
        InitializeSeedRepositoryProcessRoot);
    private static readonly Lazy<string> DefaultSeedRepositoryTemplate = new(
        () => CreateSeedRepositoryTemplate(renameInitialBranchToMain: false));
    private static readonly Lazy<string> MainSeedRepositoryTemplate = new(
        () => CreateSeedRepositoryTemplate(renameInitialBranchToMain: true));
    private static readonly long SeedRepositoryProcessStartTimeUtcTicks = GetCurrentProcessStartTimeUtcTicks();
    private static int seedRepositoryCounter;

    // Repository evidence does not make the Windows source-root placement load-bearing:
    // non-Windows uses Temp, and the Windows move from Temp recorded no rationale.
    // Keeping it here preserves current cleanup ownership while long-path behavior is unmeasured.
    // Cohort, terminal, and orphan worktree removal can delete this subtree with the worktree.
    // The sandbox ACL reset targets only .mcg-sandbox, not this .scratch subtree.
    // Moving to Temp would leave crash leftovers to OS policy unless cleanup ownership also moved.
    private static string SeedRepositoryBaseRootPath => OperatingSystem.IsWindows()
        ? Path.Combine(FindCurrentSourceRoot(), ".scratch", "mcg-wt")
        : Path.Combine(Path.GetTempPath(), "mcg-worktree-tests");

    private protected static string SeedRepositoryProcessRootPath =>
        TempRootJanitor.BuildOwnedRootPath(SeedRepositoryBaseRootPath, Environment.ProcessId);

    private protected GoalWorktreeCleanupHooksBuilder CleanupHooks { get; } = new();

    private GoalWorktreeCleanupHooks BuildCleanupHooksForRoot(string executionDirectory)
    {
        var hooks = CleanupHooks.Build();
        return hooks.BuildStorageRoot is not null
            ? hooks
            : CreateIsolatedCleanupContext(executionDirectory, hooks).Hooks;
    }

    private protected GoalWorktreeRemoveResult RemoveWorktree(
        string executionDirectory,
        GoalId goalId,
        AgentOrchestratorKernel? kernel = null) =>
        GoalWorktrees.Remove(executionDirectory, goalId, kernel, BuildCleanupHooksForRoot(executionDirectory));

    private protected GoalWorktreeRemoveResult RemoveWorktree(
        string executionDirectory,
        GoalId goalId,
        AgentOrchestratorKernel? kernel,
        int gitTimeoutMilliseconds,
        bool forceTerminalCleanup = false) =>
        GoalWorktrees.Remove(
            executionDirectory,
            goalId,
            kernel,
            gitTimeoutMilliseconds,
            forceTerminalCleanup,
            BuildCleanupHooksForRoot(executionDirectory));

    private protected GoalWorktreeRemoveResult RemoveTerminalWorktree(
        string executionDirectory,
        GoalId goalId,
        AgentOrchestratorKernel kernel) =>
        GoalWorktrees.RemoveTerminal(executionDirectory, goalId, kernel, BuildCleanupHooksForRoot(executionDirectory));

    private protected GoalWorktreeRemoveResult RemoveTerminalWorktree(
        string executionDirectory,
        GoalId goalId,
        AgentOrchestratorKernel kernel,
        bool hasRegisteredWorktree,
        bool hasBranch) =>
        GoalWorktrees.RemoveTerminal(
            executionDirectory,
            goalId,
            kernel,
            hasRegisteredWorktree,
            hasBranch,
            BuildCleanupHooksForRoot(executionDirectory));

    private protected GoalWorktreeSweepResult SweepOrphanedWorktrees(
        string executionDirectory,
        AgentOrchestratorKernel? kernel = null) =>
        GoalWorktrees.SweepOrphanedWorktrees(executionDirectory, kernel, BuildCleanupHooksForRoot(executionDirectory));

    private protected GoalOwnedEphemeralSweepResult SweepOwnedEphemeralDirectories(
        string executionDirectory,
        GoalId goalId,
        AgentOrchestratorKernel? kernel = null) =>
        GoalWorktrees.SweepOwnedEphemeralDirectories(executionDirectory, goalId, kernel, BuildCleanupHooksForRoot(executionDirectory));

    private protected GoalWorktreeCleanupBackoff? TryGetCleanupBackoff(string path) =>
        GoalWorktrees.TryGetCleanupBackoff(path, CleanupHooks.Build());

    private protected GoalWorktreeCleanupBackoff? TryGetCleanupBackoff(string executionDirectory, GoalId goalId) =>
        GoalWorktrees.TryGetCleanupBackoff(executionDirectory, goalId, BuildCleanupHooksForRoot(executionDirectory));

    private protected static AgentDefinition EchoDeveloper() => new(
        new AgentId("echo-developer"),
        "Echo Developer",
        AgentRole.Developer,
        new ModelProfile("OpenAI", "gpt-4o-mini", ModelCapability.Text, SubscriptionMode.ApiKey),
        ExecutionPolicy: AgentExecutionPolicy.SubscriptionOnly,
        Subscription: new SubscriptionLaunchProfile("local"));

    private protected static IReadOnlyList<AgentDefinition> EchoAgents() =>
    [
        EchoAgent(AgentRole.Planner),
        EchoAgent(AgentRole.Researcher),
        EchoDeveloper(),
        EchoAgent(AgentRole.Tester),
        EchoAgent(AgentRole.Reviewer)
    ];

    private protected static AgentDefinition EchoAgent(AgentRole role) => new(
        new AgentId($"echo-{role.ToString().ToLowerInvariant()}"),
        $"Echo {role}",
        role,
        new ModelProfile("OpenAI", "gpt-4o-mini", ModelCapability.Text, SubscriptionMode.ApiKey),
        ExecutionPolicy: AgentExecutionPolicy.SubscriptionOnly,
        Subscription: new SubscriptionLaunchProfile("local"));

    private protected static WorkerProfileCatalog EchoProfiles() => new(
    [
        new WorkerProfile("local", "git add -A; if ((git status --short).Length -gt 0) { git commit -m Lifecycle-work }; Write-Output {subscriptionModelName}")
    ]);

    private protected static TimeSpan FastLifecyclePollInterval => TimeSpan.FromMilliseconds(1);

    private protected static Task SkipLifecycleSleep(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;

    private protected static Func<Goal, Task<RunGoalService.RunGoalResult>> CreateFastLifecycleRunGoal(
        AgentOrchestratorKernel kernel,
        string repo)
    {
        return goal =>
        {
            var worktreePath = GoalWorktrees.Ensure(repo, goal.Id);
            var sourcePath = Path.Combine(worktreePath, "src", $"lifecycle-{goal.Id.Value[..8]}.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            File.WriteAllText(sourcePath, "// fake lifecycle work");
            RunGit(worktreePath, "add", "-A");
            if (!string.IsNullOrWhiteSpace(RunGitOutput(worktreePath, "status", "--short")))
            {
                RunGit(worktreePath, "commit", "-m", "Lifecycle-work");
            }

            var completedTasks = new List<RunGoalService.RunGoalTaskSummary>();
            foreach (var task in goal.Tasks)
            {
                kernel.RecordTaskVerification(
                    goal.Id,
                    task.Id,
                    ManualVerificationRecorder.Create(true, "Fake lifecycle run-goal passed.", worktreePath, DateTimeOffset.UtcNow));
                completedTasks.Add(new RunGoalService.RunGoalTaskSummary(
                    TaskDisplayNumber.Resolve(goal, task.Id),
                    task.Id.Value,
                    task.Description,
                    Succeeded: true,
                    OutputTail: null));
            }

            return Task.FromResult(new RunGoalService.RunGoalResult(
                Executed: true,
                StopReason: "Goal completed.",
                BlockingAction: null,
                CompletedTasks: completedTasks,
                StopEvidence: null));
        };
    }

    private protected static InMemoryModelProviderRegistry SeedSpecRefiner(OrchestratorWorkspace workspace)
    {
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        return new InMemoryModelProviderRegistry([
            new FakeSmokeProvider("{}", providerName: "fake-refiner")
        ]);
    }

    private static string CreateSeededGitRepository(
        bool renameInitialBranchToMain = false,
        string? containerParent = null)
    {
        var template = renameInitialBranchToMain
            ? MainSeedRepositoryTemplate.Value
            : DefaultSeedRepositoryTemplate.Value;
        var container = Path.Combine(
            containerParent ?? EnsureSeedRepositoryProcessRoot(),
            BuildSeedRepositoryContainerName(
                SeedRepositoryProcessStartTimeUtcTicks,
                Interlocked.Increment(ref seedRepositoryCounter)));
        var repo = Path.Combine(container, "repo");
        try
        {
            CopyDirectory(template, repo);
            return repo;
        }
        catch
        {
            DeleteDirectory(repo);
            throw;
        }
    }

    private static string CreateSeedRepositoryTemplate(bool renameInitialBranchToMain)
    {
        var templateName = renameInitialBranchToMain ? ".template-main" : ".template-default";
        var repo = Path.Combine(EnsureSeedRepositoryProcessRoot(), templateName, "repo");
        try
        {
            Directory.CreateDirectory(repo);
            RunGit(repo, "init");
            RunGit(repo, "config", "user.email", "tests@example.com");
            RunGit(repo, "config", "user.name", "Worktree Tests");
            File.AppendAllText(
                Path.Combine(repo, ".git", "info", "exclude"),
                ".orchestrator/" + Environment.NewLine);
            File.WriteAllText(Path.Combine(repo, "seed.txt"), "seed");
            RunGit(repo, "add", "-A");
            RunGit(repo, "commit", "-m", "Seed");
            if (renameInitialBranchToMain)
            {
                RunGit(repo, "branch", "-M", "main");
            }

            return repo;
        }
        catch (Exception exception)
        {
            DeleteDirectory(repo);
            throw new InvalidOperationException(
                $"Seed repository template '{templateName}' could not be created.",
                exception);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var sourceDirectory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, sourceDirectory)));
        }

        foreach (var sourceFile in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destinationFile = Path.Combine(destination, Path.GetRelativePath(source, sourceFile));
            File.Copy(sourceFile, destinationFile);
            // Windows Git uses creation time as ctime. Preserve the seed index's stat
            // identity so a cached setup overlay does not require another Git refresh.
            if (OperatingSystem.IsWindows()) File.SetCreationTimeUtc(destinationFile, File.GetCreationTimeUtc(sourceFile));
            File.SetLastWriteTimeUtc(destinationFile, File.GetLastWriteTimeUtc(sourceFile));
        }
    }

    private protected static string EnsureSeedRepositoryProcessRoot() => SeedRepositoryProcessRoot.EnsureInitialized();

    private protected static string BuildSeedRepositoryContainerName(
        long processStartTimeUtcTicks,
        int sequence) =>
        $"{processStartTimeUtcTicks.ToString("x", CultureInfo.InvariantCulture)}-{sequence.ToString("x", CultureInfo.InvariantCulture)}";

    private static long GetCurrentProcessStartTimeUtcTicks()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }

    private static string InitializeSeedRepositoryProcessRoot() =>
        SeedRepositoryRootInitializer.CreateProcessRoot(
            SeedRepositoryProcessRootPath,
            TempRootJanitor.DeleteTree,
            path => Directory.CreateDirectory(path));

    private protected static (string Repo, string Worktree) CreateGoalBranchScenario(
        string repo, GoalId goalId, string relativePath, string content, string message = "Goal work",
        GoalBranchScenarioTemplate.BaseKind kind = GoalBranchScenarioTemplate.BaseKind.GoalWorktreeDefault) =>
        (repo, GoalBranchScenarioTemplate.Materialize(repo, kind, goalId, relativePath, content, message));

    private protected static string CreateSeededRepository()
    {
        var root = CreateSeededGitRepository();
        SeededStateDatabaseTemplate.CopyTo(
            OrchestratorWorkspace.ForDirectory(root).SqliteStatePath);
        return root;
    }

    private protected static string CreateSeededRepository(string containerParent)
    {
        var root = CreateSeededGitRepository(containerParent: containerParent);
        SeededStateDatabaseTemplate.CopyTo(
            OrchestratorWorkspace.ForDirectory(root).SqliteStatePath);
        return root;
    }

    private protected static string CreateSeededGitRepositoryForIsolation() =>
        CreateSeededGitRepository();

    private protected static string CreateReducedAcceptanceCohortRepository(
        bool renameInitialBranchToMain = true, string? containerParent = null)
    {
        var repo = CreateSeededGitRepository(renameInitialBranchToMain, containerParent);
        var statePath = OrchestratorWorkspace.ForDirectory(repo).SqliteStatePath;
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        File.WriteAllBytes(statePath, MigratedStateTemplate.Value.ToArray());
        return repo;
    }

    private static ImmutableArray<byte> CreateMigratedStateTemplate() =>
        [.. SeededStateDatabaseTemplate.Build()];

    private protected static bool HasCleanupNeededRecord(string repo, string cleanupPath, string reason)
    {
        var statePath = Path.Combine(repo, ".orchestrator", "state.db");
        if (!File.Exists(statePath))
        {
            return false;
        }

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = statePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        using var command = conn.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM worktree_cleanup_backoff
            WHERE path = $path AND reason = $reason;
            """;
        command.Parameters.AddWithValue("$path", NormalizePath(cleanupPath));
        command.Parameters.AddWithValue("$reason", reason);
        return Convert.ToInt32(command.ExecuteScalar()) > 0;
    }

    private protected static bool HasAnyCleanupNeededRecord(string repo, string cleanupPath)
    {
        var statePath = Path.Combine(repo, ".orchestrator", "state.db");
        if (!File.Exists(statePath))
        {
            return false;
        }

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = statePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        using var command = conn.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM worktree_cleanup_backoff
            WHERE path = $path;
            """;
        command.Parameters.AddWithValue("$path", NormalizePath(cleanupPath));
        return Convert.ToInt32(command.ExecuteScalar()) > 0;
    }

    private protected static int CleanupJournalSkipCount(string repo, string cleanupPath)
    {
        var statePath = Path.Combine(repo, ".orchestrator", "state.db");
        if (!File.Exists(statePath))
        {
            return 0;
        }

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = statePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        using var command = conn.CreateCommand();
        command.CommandText = """
            SELECT skip_count
            FROM worktree_cleanup_journal
            WHERE path = $path;
            """;
        command.Parameters.AddWithValue("$path", NormalizePath(cleanupPath));
        return Convert.ToInt32(command.ExecuteScalar() ?? 0);
    }

    private protected static Goal CreateCompletedGoal(AgentOrchestratorKernel kernel, string objective, string repo)
    {
        var goal = kernel.CreateGoal(objective, [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var task = goal.Tasks.Single();
        kernel.RecordTaskVerification(
            goal.Id,
            task.Id,
            ManualVerificationRecorder.Create(true, "Passed.", repo, DateTimeOffset.UtcNow));
        Assert.Equal(GoalStatus.Verified, goal.Status);
        return goal;
    }

    private protected static CliExecutionContext CreateAcceptanceContext(
        AgentOrchestratorKernel kernel,
        string repo,
        Goal currentGoal)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(repo);
        var fakeVerifier = FakeAcceptanceVerifier.Passed();
        return new CliExecutionContext(
            kernel,
            workspace,
            new InMemoryModelProviderRegistry([]),
            AgentCatalog.Default().Agents,
            WorkerProfileCatalog.Default(),
            currentGoal)
        {
            AcceptanceVerifier = fakeVerifier,
            CleanupContext = CreateIsolatedCleanupContext(repo),
            RunInjectedAcceptanceVerifierInCurrentProcess = true
        };
    }

    private protected List<(string Path, int Budget)> CaptureBuildServerShutdownRequests()
    {
        var requests = new List<(string Path, int Budget)>();
        CleanupHooks.BuildServerShutdown = (path, budget) => requests.Add((path, budget));
        return requests;
    }

    private protected static void AssertBuildServerShutdownRequests(
        List<(string Path, int Budget)> requests, string expectedPath)
    {
        Assert.NotEmpty(requests);
        Assert.All(requests, request =>
        {
            Assert.Equal(expectedPath, request.Path);
            Assert.InRange(request.Budget, 1, GitCli.DefaultTimeoutMilliseconds);
        });
    }

    private protected static WorktreeCleanupContext CreateIsolatedCleanupContext(
        string repo,
        GoalWorktreeCleanupHooks? hooks = null) =>
        new((hooks ?? new GoalWorktreeCleanupHooks()) with
        {
            BuildStorageRoot = new DotnetBuildStorageRoot(Path.Combine(repo, ".orchestrator", "test-dotnet"))
        });

    private protected static void RecordCancelledProcess(
        AgentOrchestratorKernel kernel,
        GoalId goalId,
        TaskId taskId,
        int processId,
        string workingDirectory)
    {
        var startedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        var artifactPrefix = Path.Combine(workingDirectory, $"cancelled-{taskId.Value[..8]}");
        var standardOutputPath = artifactPrefix + ".out.log";
        var standardErrorPath = artifactPrefix + ".err.log";
        var exitCodePath = artifactPrefix + ".exit.txt";
        kernel.RecordTaskDispatch(
            goalId,
            taskId,
            new TaskDispatchRecord("codex-cli", "codex exec prompt.md", workingDirectory, startedAt));
        kernel.RecordTaskProcessStarted(
            goalId,
            taskId,
            new TaskProcessRecord(processId, "codex exec prompt.md", workingDirectory, standardOutputPath, standardErrorPath, exitCodePath, startedAt, null, null));
        kernel.RecordTaskProcessCancelled(
            goalId,
            taskId,
            new TaskProcessRecord(processId, "codex exec prompt.md", workingDirectory, standardOutputPath, standardErrorPath, exitCodePath, startedAt, DateTimeOffset.UtcNow, null, WasCancelled: true));
    }

    private protected static Process StartLongRunningHelper()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "ping.exe" : "sleep",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (OperatingSystem.IsWindows())
        {
            startInfo.ArgumentList.Add("-n");
            startInfo.ArgumentList.Add("30");
            startInfo.ArgumentList.Add("127.0.0.1");
        }
        else
        {
            startInfo.ArgumentList.Add("30");
        }

        return Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start long-running helper process.");
    }

    private protected static (int ExitCode, string Stdout, string Stderr) RunOrchestratorSqliteTool(
        string workingDirectory,
        string? repositoryRootEnvironment,
        params string[] arguments)
    {
        var toolPath = Path.Combine(AppContext.BaseDirectory, "OrchestratorSqliteTools.dll");
        Assert.True(File.Exists(toolPath), $"Built OrchestratorSqliteTools assembly not found: {toolPath}");
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        var inheritedEnvironment = new Dictionary<string, string?>(startInfo.Environment, StringComparer.OrdinalIgnoreCase);
        startInfo.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_X86" })
        {
            if (inheritedEnvironment.TryGetValue(name, out var value))
                startInfo.Environment[name] = value;
        }
        if (repositoryRootEnvironment is not null)
            startInfo.Environment[OrchestratorWorkspace.RepoRootEnvironmentVariable] = repositoryRootEnvironment;
        startInfo.ArgumentList.Add(toolPath);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start OrchestratorSqliteTools.");
        var stdoutDrain = process.StandardOutput.ReadToEndAsync();
        var stderrDrain = process.StandardError.ReadToEndAsync();
        var exited = process.WaitForExit(TimeSpan.FromSeconds(90));
        if (!exited)
            StopProcess(process);

        var stdout = stdoutDrain.GetAwaiter().GetResult();
        var stderr = stderrDrain.GetAwaiter().GetResult();
        Assert.True(exited, "OrchestratorSqliteTools did not exit within 90 seconds.");
        Assert.True(process.ExitCode is 0 or 1 or 2,
            $"OrchestratorSqliteTools crashed: exit={process.ExitCode}; stdout={stdout}; stderr={stderr}");
        Assert.DoesNotContain("Unhandled exception", stdout + stderr, StringComparison.OrdinalIgnoreCase);
        return (process.ExitCode, stdout, stderr);
    }

    private protected static void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private protected sealed class RecordingGoalLifecycleEventWriter(List<string> order) : IGoalLifecycleEventWriter
    {
        public void AppendTimelineEvent(ProgressEvent progressEvent) { }
        public void AppendGoalCreated(GoalId goalId, string objective) { }
        public void AppendClarificationNeeded(GoalId goalId, string clarificationId) { }
        public void AppendStaleClarificationDetected(GoalId goalId, IReadOnlyList<string> staleTopicKeys, string recoveryCommand) { }
        public void AppendTaskDispatched(GoalId goalId, TaskId taskId, AgentRole role, string workerName) { }
        public void AppendWorkerProgress(GoalId goalId, long stdoutBytes, long stderrBytes, DateTimeOffset lastProgressAt) { }

        public void AppendAcceptanceResult(GoalId goalId, bool pass, IReadOnlyList<string> failures)
        {
            if (pass)
            {
                order.Add("mark-landed");
            }
        }

        public void AppendAcceptanceCriterionWaived(GoalId goalId, string criterion, string actor, DateTimeOffset recordedAt, string reason, string capturedAcceptanceCriteriaHash) { }

        public void AppendGoalLanded(GoalId goalId, string integrationBranch, string goalBranch) { }
        public void AppendGoalLandedFromAncestry(GoalId goalId, string goalBranch, string branchTip, string mainSha) { }
        public void AppendGoalLandedFromMergeEvidence(GoalId goalId, string goalBranch, string integrateSha, string mainSha) { }

        public void AppendGoalEscalated(GoalId goalId, GoalLifecycleState state, string reason, string source) { }

        public void AppendCleanedUp(GoalId goalId) => order.Add("remove-worktree");

        public void AppendProgressiveReviewGlanceReceipt(
            GoalId goalId,
            TaskId taskId,
            string trigger,
            string inputsHash,
            string verdict,
            string note,
            int inputTokens,
            int outputTokens,
            int totalTokens,
            TimeSpan wallTime,
            string? model,
            string? profile) { }

        public void AppendProgressiveReviewGlanceSummary(
            GoalId goalId,
            int totalGlances,
            int onTrack,
            int concern,
            int fundamentalMisdirection,
            int invalid,
            int totalTokens) { }
    }

    private protected sealed class CapturingGoalWorktreeService(GoalWorktreeCleanupHooks cleanupHooks) : ICliGoalWorktreeService
    {
        public int? RemoveTimeoutMilliseconds { get; private set; }

        public Func<string, GoalId, AgentOrchestratorKernel?, int?, GoalWorktreeRemoveResult>? RemoveOverride { get; init; }
        public Func<string, GoalId, AgentOrchestratorKernel, GoalWorktreeRemoveResult>? RemoveTerminalNowOverride { get; init; }

        public string BranchName(GoalId goalId) => GoalWorktrees.BranchName(goalId);

        public string Ensure(string executionDirectory, GoalId goalId) => GoalWorktrees.Ensure(executionDirectory, goalId, cleanupHooks);

        public string? TryResolve(string executionDirectory, GoalId goalId) => GoalWorktrees.TryResolve(executionDirectory, goalId);

        public GoalWorktreeRemoveResult Remove(
            string executionDirectory,
            GoalId goalId,
            AgentOrchestratorKernel? kernel = null,
            int? gitTimeoutMilliseconds = null)
        {
            RemoveTimeoutMilliseconds = gitTimeoutMilliseconds;
            if (RemoveOverride is not null)
            {
                return RemoveOverride(executionDirectory, goalId, kernel, gitTimeoutMilliseconds);
            }

            return gitTimeoutMilliseconds is { } timeout
                ? GoalWorktrees.Remove(
                    executionDirectory,
                    goalId,
                    kernel,
                    timeout,
                    hooks: cleanupHooks)
                : GoalWorktrees.Remove(
                    executionDirectory,
                    goalId,
                    kernel,
                    cleanupHooks);
        }

        public GoalWorktreeRemoveResult RemoveTerminalNow(
            string executionDirectory,
            GoalId goalId,
            AgentOrchestratorKernel kernel) =>
            RemoveTerminalNowOverride is not null
                ? RemoveTerminalNowOverride(executionDirectory, goalId, kernel)
                : GoalWorktrees.RemoveTerminalNow(
                    executionDirectory,
                    goalId,
                    kernel,
                    cleanupHooks);

        public bool IsGitWorkTree(string executionDirectory) => GoalWorktrees.IsGitWorkTree(executionDirectory);

        public GoalWorktreeMergeResult? TryFastForwardMerge(string executionDirectory, GoalId goalId) =>
            GoalWorktrees.TryFastForwardMerge(executionDirectory, goalId);

        public GoalWorktreeRebaseResult TryRebaseOntoMain(string executionDirectory, GoalId goalId) =>
            GoalWorktrees.TryRebaseOntoMain(executionDirectory, goalId);

        public bool NeedsRebaseOntoMain(string executionDirectory, GoalId goalId) =>
            GitCli.Run(executionDirectory, "merge-base", "--is-ancestor", "HEAD", BranchName(goalId)).ExitCode != 0;

        public bool IsWorktreeClean(string executionDirectory, GoalId goalId) =>
            GoalWorktrees.IsWorktreeClean(executionDirectory, goalId);

        public bool HasChangesAgainstMain(string executionDirectory, GoalId goalId) =>
            GoalWorktrees.HasChangesAgainstMain(executionDirectory, goalId);

        public string ResolveHead(string worktreePath)
        {
            var result = GitCli.Run(worktreePath, "rev-parse", "HEAD");
            return result.Succeeded ? result.Output.Trim() : string.Empty;
        }

        public IReadOnlyList<string> GetChangedFiles(string worktreePath) =>
            GoalAcceptanceEvidenceBundleBuilder.GetChangedFiles(worktreePath, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default);

        public GoalAcceptanceEvidenceBundle BuildAcceptanceEvidence(
            AgentOrchestratorKernel kernel,
            Goal goal,
            string? worktreePath,
            AcceptanceVerificationResult? verification,
            bool verificationSkipped,
            string? executionDirectory = null,
            bool verificationAlreadyPassed = false) =>
            new DefaultCliGoalWorktreeService(new WorktreeCleanupContext(cleanupHooks)).BuildAcceptanceEvidence(
                kernel,
                goal,
                worktreePath,
                verification,
                verificationSkipped,
                executionDirectory,
                verificationAlreadyPassed);
    }

    private protected sealed class FakeAcceptanceVerifier(
        AcceptanceVerificationResult? result,
        Action? onRun = null,
        Exception? exception = null) : IGoalAcceptanceVerifier
    {
        public int RunCount { get; private set; }
        public bool StableSlotLeaseObserved { get; private set; }
        public DotnetBuildEnvironment? ObservedEnvironment { get; private set; }

        public Task<AcceptanceVerificationResult> RunOwnedAsync(
            string worktreePath,
            GoalId? goalId,
            IReadOnlyList<string>? changedFiles,
            int? stableSlotIndex,
            DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner)
        {
            RunCount++;
            StableSlotLeaseObserved |= stableSlotLease is not null && stableSlotIndex is not null;
            ObservedEnvironment = stableSlotLease?.Environment;
            onRun?.Invoke();
            if (exception is not null)
                throw exception;

            var configuredResult = Assert.IsType<AcceptanceVerificationResult>(result);
            return Task.FromResult(AddPolicyRequiredChecks(configuredResult, changedFiles ?? []));
        }

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(
            string worktreePath,
            GoalId? goalId,
            string request,
            IAcceptanceFocusedVerificationOwner executionOwner,
            int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null,
            bool runBaselineArm = false)
        {
            if (exception is not null)
                throw exception;

            return Task.FromResult(new FocusedEvidenceRunResult(
                request,
                Accepted: true,
                Passed: true,
                Summary: "focused evidence passed",
                Checks: []));
        }

        private static AcceptanceVerificationResult AddPolicyRequiredChecks(
            AcceptanceVerificationResult result,
            IReadOnlyList<string> changedFiles)
        {
            if (!result.Passed)
                return result;

            var checks = result.Checks?.ToList() ?? [];
            var existing = checks
                .Select(check => check.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var policy = VerificationPolicyCompiler.Compile(
                AgentRole.Reviewer,
                goalObjective: string.Empty,
                taskDescription: string.Empty,
                verificationPlan: null,
                changedFiles);
            foreach (var check in policy.Checks.Where(check =>
                check.Required &&
                !check.Kind.StartsWith("manual", StringComparison.OrdinalIgnoreCase) &&
                existing.Add(check.Name)))
            {
                checks.Add(new AcceptanceCheckResult(check.Name, true, 0, null));
            }

            return result with { Checks = checks };
        }

        public static FakeAcceptanceVerifier Passed(Action? onRun = null) =>
            new(
                new AcceptanceVerificationResult(
                    Passed: true,
                    Skipped: false,
                    ExitCode: 0,
                    OutputTail: null,
                    Checks: [new AcceptanceCheckResult("fake acceptance", true, 0, null)]),
                onRun);

        public static FakeAcceptanceVerifier Failed(string outputTail, Action? onRun = null) =>
            new(
                new AcceptanceVerificationResult(
                    Passed: false,
                    Skipped: false,
                    ExitCode: 1,
                    OutputTail: outputTail,
                    Checks: [new AcceptanceCheckResult("fake acceptance", false, 1, outputTail)]),
                onRun);

        public static FakeAcceptanceVerifier Timeout(Action? onRun = null) =>
            new(
                new AcceptanceVerificationResult(
                    Passed: false,
                    Skipped: false,
                    ExitCode: -1,
                    OutputTail: "Verification command timed out after elapsed=25m budget=25m.\nCommand: dotnet test infrastructure\nstdout: C:\\temp\\acc.out\nstderr: C:\\temp\\acc.err\nLast output:\nstill running",
                    ArtifactsPath: "C:\\artifacts\\goal-acceptance",
                    Checks:
                    [
                        new AcceptanceCheckResult(
                            "acceptance-check-timeout: infrastructure-tests elapsed=25m budget=25m",
                            false,
                            -1,
                            "Verification command timed out after elapsed=25m budget=25m.\nCommand: dotnet test infrastructure\nLast output:\nstill running",
                            "C:\\artifacts\\goal-acceptance",
                            ResultSummary: "elapsed=25m budget=25m")
                    ]),
                onRun);

        public static FakeAcceptanceVerifier Throws(Exception exception, Action? onRun = null) =>
            new(null, onRun, exception);
    }

    private protected static bool BranchExists(string workingDirectory, string branch)
    {
        return RunGitExitCode(workingDirectory, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}") == 0;
    }

    private protected static void RunGit(string workingDirectory, params string[] arguments)
    {
        InfrastructureTestSupport.RunGitWithCommitPostcondition(workingDirectory, arguments);
    }

    private protected static (int ExitCode, string Stdout, string Stderr) RunInvokeRepoGit(
        string repositoryRoot,
        params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = repositoryRoot
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(
            ".\\scripts\\Invoke-RepoScript.ps1 scripts\\Invoke-Git.ps1 " + string.Join(' ', arguments));

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start Invoke-RepoScript.ps1.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(60000), "Invoke-RepoScript.ps1 did not exit within 60 seconds.");
        return (process.ExitCode, output, error);
    }

    private protected static string RunGitOutput(string workingDirectory, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunGitProbe(workingDirectory, arguments);
        InfrastructureTestSupport.RequireCompleteGitOutput(result);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed with exit {result.ExitCode}: {result.StandardError}; {result}");
        }

        return result.StandardOutput.Trim();
    }

    private protected static int RunGitExitCode(string workingDirectory, params string[] arguments)
    {
        return RunGitExitCode(workingDirectory, arguments, out _, out _);
    }

    private protected static int RunGitExitCode(
        string workingDirectory,
        string[] arguments,
        out string output,
        out string error)
    {
        var result = InfrastructureTestSupport.RunGitProbe(workingDirectory, arguments);
        output = result.StandardOutput;
        error = result.StandardError;
        if (result.ExitCode is int exitCode)
        {
            return exitCode;
        }

        throw new InvalidOperationException(
            $"git {string.Join(' ', arguments)} produced no exit code: " +
            $"classification={result.Classification}; processStarted={result.ProcessStarted}; " +
            $"timedOut={result.TimedOut}; drainTimedOut={result.DrainTimedOut}; " +
            $"drainFailed={result.DrainFailed}; stdoutBytes={result.StandardOutputByteCount}; " +
            $"stderrBytes={result.StandardErrorByteCount}; stderr={result.StandardError}");
    }

    private protected static (int ExitCode, string Stdout, string Stderr) ReadSeedHeadCommitId(
        string repo)
    {
        var arguments = new[] { "rev-parse", "--verify", "HEAD^{commit}" };
        var exitCode = RunGitExitCode(repo, arguments, out var output, out var error);
        return (exitCode, output, error);
    }

    private protected static string DescribeSeedHeadState(
        string repo,
        (int ExitCode, string Stdout, string Stderr) failingHead)
    {
        var receipt = new List<string>
        {
            $"failing rev-parse --verify HEAD^{{commit}} exit={failingHead.ExitCode}",
            $"failing rev-parse stdoutLength={failingHead.Stdout.Length} stdout={FormatReceiptValue(failingHead.Stdout)}",
            $"failing rev-parse stderr={FormatReceiptValue(failingHead.Stderr)}",
        };

        try
        {
            var head = ReadSeedHeadCommitId(repo);
            receipt.Add($"subsequent rev-parse --verify HEAD^{{commit}} exit={head.ExitCode}");
            receipt.Add($"subsequent rev-parse stdoutLength={head.Stdout.Length} stdout={FormatReceiptValue(head.Stdout)}");
            receipt.Add($"subsequent rev-parse stderr={FormatReceiptValue(head.Stderr)}");
        }
        catch (Exception ex)
        {
            receipt.Add($"subsequent rev-parse exception={FormatReceiptException(ex)}");
        }

        try
        {
            var exitCode = RunGitExitCode(repo, "cat-file", "-e", "HEAD^{commit}");
            receipt.Add($"cat-file -e HEAD^{{commit}} exit={exitCode}");
        }
        catch (Exception ex)
        {
            receipt.Add($"cat-file exception={FormatReceiptException(ex)}");
        }

        try
        {
            var arguments = new[] { "status", "--porcelain=v2", "--branch" };
            var exitCode = RunGitExitCode(repo, arguments, out var output, out var error);
            receipt.Add($"status --porcelain=v2 --branch exit={exitCode}");
            receipt.Add($"status stdout={FormatReceiptValue(output)}");
            receipt.Add($"status stderr={FormatReceiptValue(error)}");
        }
        catch (Exception ex)
        {
            receipt.Add($"status exception={FormatReceiptException(ex)}");
        }

        try
        {
            var gitPath = Path.Combine(repo, ".git");
            var gitKind = Directory.Exists(gitPath)
                ? "directory"
                : File.Exists(gitPath)
                    ? "file"
                    : "missing";
            receipt.Add($".git kind={gitKind}");

            if (File.Exists(gitPath))
            {
                receipt.Add($".git contents={FormatReceiptValue(File.ReadAllText(gitPath))}");
            }

            var headPath = Path.Combine(gitPath, "HEAD");
            var headText = File.Exists(headPath) ? File.ReadAllText(headPath) : string.Empty;
            receipt.Add($".git/HEAD exists={File.Exists(headPath)} contents={FormatReceiptValue(headText)}");

            const string SymrefPrefix = "ref: ";
            if (headText.StartsWith(SymrefPrefix, StringComparison.Ordinal))
            {
                var refName = headText[SymrefPrefix.Length..].Trim();
                var refPath = Path.Combine(
                    gitPath,
                    refName.Replace('/', Path.DirectorySeparatorChar));
                receipt.Add(
                    $"HEAD symref={FormatReceiptValue(refName)} looseRefExists={File.Exists(refPath)} " +
                    $"looseRefContents={FormatReceiptValue(File.Exists(refPath) ? File.ReadAllText(refPath) : string.Empty)}");
            }

            receipt.Add($"packed-refs exists={File.Exists(Path.Combine(gitPath, "packed-refs"))}");
        }
        catch (Exception ex)
        {
            receipt.Add($"git metadata exception={FormatReceiptException(ex)}");
        }

        receipt.Add(DescribeDirectoryEntries("repo entries", repo));
        receipt.Add(DescribeDirectoryEntries(
            "refs/heads entries",
            Path.Combine(repo, ".git", "refs", "heads")));
        return string.Join(Environment.NewLine, receipt);

        static string DescribeDirectoryEntries(string label, string path)
        {
            try
            {
                if (!Directory.Exists(path))
                {
                    return $"{label}=<missing>";
                }

                var entries = Directory.EnumerateFileSystemEntries(path)
                    .Select(Path.GetFileName)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();
                return $"{label}={FormatReceiptValue(string.Join(", ", entries))}";
            }
            catch (Exception ex)
            {
                return $"{label} exception={FormatReceiptException(ex)}";
            }
        }

        static string FormatReceiptValue(string value) =>
            $"'{value.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)}'";

        static string FormatReceiptException(Exception ex) =>
            $"{ex.GetType().Name}: {FormatReceiptValue(ex.Message)}";
    }

    private protected static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    private protected static string NormalizePathSeparators(string path) =>
        path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    private protected static void DeleteDirectory(string path)
    {
        if (TryResolveOwnedSeedContainer(SeedRepositoryProcessRootPath, path, out var container))
        {
            _ = TempRootJanitor.DeleteTree(container);
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup; temp directories are pruned by the OS.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private protected static bool TryResolveOwnedSeedContainer(
        string processRoot,
        string path,
        out string container)
    {
        container = string.Empty;
        var normalizedPath = NormalizePath(path);
        if (!string.Equals(Path.GetFileName(normalizedPath), "repo", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var candidate = Path.GetDirectoryName(normalizedPath);
        var candidateParent = candidate is null ? null : Path.GetDirectoryName(candidate);
        if (candidateParent is null ||
            !string.Equals(
                NormalizePath(candidateParent),
                NormalizePath(processRoot),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        container = candidate!;
        return true;
    }

    private protected static string FindCurrentSourceRoot([CallerFilePath] string sourceFilePath = "")
    {
        if (VerifiedRepositoryRoot.TryGetVerifiedRoot(out var verifiedRoot))
            return verifiedRoot;

        var directory = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(sourceFilePath))
            ?? throw new DirectoryNotFoundException($"Could not resolve source directory from '{sourceFilePath}'."));
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "mcg-orchestrator.cmd")) &&
                File.Exists(Path.Combine(directory.FullName, "scripts", "Start-OrchestratorCommand.ps1")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate launcher source files from source file path '{sourceFilePath}'.");
    }

    private protected sealed class RecordingSandboxAclHelper : ISandboxAclHelper
    {
        public List<string> ResetPaths { get; } = [];
        public List<int> TimeoutMilliseconds { get; } = [];

        public void ResetSandboxAcl(string worktreePath, int timeoutMilliseconds)
        {
            ResetPaths.Add(worktreePath);
            TimeoutMilliseconds.Add(timeoutMilliseconds);
        }
    }

    private protected sealed class TimeoutSandboxAclHelper(RecordingSandboxAclHelper inner, Action afterReset) : ISandboxAclHelper
    {
        public void ResetSandboxAcl(string worktreePath, int timeoutMilliseconds)
        {
            inner.ResetSandboxAcl(worktreePath, timeoutMilliseconds);
            afterReset();
        }
    }

    private protected sealed class ThrowingTransactionalStateRepository : ITransactionalOrchestratorStateRepository
    {
        public int LoadCount { get; private set; }

        public int TransactionCount { get; private set; }

        public Task<AgentOrchestratorKernel> LoadAsync(CancellationToken cancellationToken = default)
        {
            LoadCount++;
            throw new InvalidOperationException("repo-process command should not load persistent state");
        }

        public Task<AgentOrchestratorKernel> LoadGoalsAsync(
            IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default)
        {
            LoadCount++;
            throw new InvalidOperationException("repo-process command should not load goal state");
        }

        public Task SaveAsync(AgentOrchestratorKernel kernel, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("repo-process command should not save persistent state");

        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("repo-process command should not list goal metadata");

        public Task<IReadOnlyList<GoalSummary>> ListConductLoopGoalMetadataAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("repo-process command should not list conduct metadata");

        public Task<IReadOnlyList<GoalId>> ListGoalIdsWithCompletedHumanInputAsync(
            IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("repo-process command should not query human input metadata");

        public Task<IReadOnlyList<ModelFitHistoryRow>> ListModelFitHistoryAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("repo-process command should not list model fit history");

        public Task<IReadOnlyList<ModelOutcomeRecord>> BuildModelOutcomeScorecardAsync(
            int windowSize = ModelOutcomeScorecard.DefaultWindowSize,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("repo-process command should not build model outcomes");

        public Task<ModelFitBestFit?> QueryBestFitForRoleAsync(AgentRole role, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("repo-process command should not query best fit");

        public Task<T> TransactAsync<T>(
            Func<AgentOrchestratorKernel, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
            CancellationToken cancellationToken = default)
        {
            TransactionCount++;
            throw new InvalidOperationException("repo-process command should not transact persistent state");
        }

        public Task<T> TransactAsync<T>(
            Func<AgentOrchestratorKernel, Func<Task>, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
            CancellationToken cancellationToken = default)
        {
            TransactionCount++;
            throw new InvalidOperationException("repo-process command should not transact persistent state");
        }

        public Task<GoalSnapshot?> LoadGoalAsync(GoalId goalId, CancellationToken cancellationToken = default)
        {
            LoadCount++;
            throw new InvalidOperationException("repo-process command should not load goal snapshots");
        }

        public Task SaveGoalSnapshotsAsync(
            IReadOnlyCollection<GoalSnapshot> goals,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("repo-process command should not save goal snapshots");

        public Task<T> TransactGoalAsync<T>(
            GoalId goalId,
            Func<GoalSnapshot?, CancellationToken, Task<(bool ShouldSave, GoalSnapshot? NewSnapshot, T Result)>> transaction,
            CancellationToken cancellationToken = default)
        {
            TransactionCount++;
            throw new InvalidOperationException("repo-process command should not transact goal state");
        }
    }

    private protected sealed class TestClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }
}
