using System.Text.Json;
using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[Xunit.Collection(TestCollections.EnvMutation)]
[Xunit.Trait("Isolation", "EnvMutation")]
public sealed class GoalLifecycleEventWriterTests
{
    [Xunit.Theory]
    [Xunit.InlineData("master", "master")]
    [Xunit.InlineData(null, "main")]
    public void LandingEvidenceEventsRecordConfiguredOrDefaultBranch(string? configured, string expected)
    {
        var root = CreateTempDirectory();
        try
        {
            var goalId = GoalId.New();
            var writer = new GoalLifecycleEventWriter(root, integrationBranch: configured);
            writer.AppendGoalLandedFromAncestry(goalId, "goal/example", "tip", "trunk");
            writer.AppendGoalLandedFromMergeEvidence(goalId, "goal/example", "integrate", "trunk");
            var lines = File.ReadAllLines(Path.Combine(root, $"{goalId.Value}.jsonl"));
            Xunit.Assert.Equal(2, lines.Length);
            Xunit.Assert.All(lines, line =>
            {
                using var document = JsonDocument.Parse(line);
                Xunit.Assert.Equal(expected, document.RootElement.GetProperty("integrationBranch").GetString());
            });
            using var ancestry = JsonDocument.Parse(lines[0]);
            using var merge = JsonDocument.Parse(lines[1]);
            Xunit.Assert.Equal("ancestry", ancestry.RootElement.GetProperty("source").GetString());
            Xunit.Assert.Equal("merge-evidence", merge.RootElement.GetProperty("source").GetString());
        }
        finally { DeleteDirectory(root); }
    }

    // A single kernel operation can interleave timeline entries and immediate lifecycle
    // notifications. Checkpoint before each notification so this reader sees both in order.
    private sealed class CheckpointingWriter(IGoalLifecycleEventWriter inner, Action save) : IGoalLifecycleEventWriter
    {
        public void AppendGoalStatusTransition(GoalId goalId, GoalStatus from, GoalStatus to, string site)
        {
            save();
            inner.AppendGoalStatusTransition(goalId, from, to, site);
        }

        public void AppendTaskStatusTransition(GoalId goalId, TaskId taskId, WorkTaskStatus from, WorkTaskStatus to, string site)
        {
            save();
            inner.AppendTaskStatusTransition(goalId, taskId, from, to, site);
        }

        public void AppendGoalCreated(GoalId goalId, string objective) => inner.AppendGoalCreated(goalId, objective);
        public void AppendClarificationNeeded(GoalId goalId, string clarificationId) => inner.AppendClarificationNeeded(goalId, clarificationId);
        public void AppendStaleClarificationDetected(GoalId goalId, IReadOnlyList<string> keys, string command) => inner.AppendStaleClarificationDetected(goalId, keys, command);
        public void AppendTaskDispatched(GoalId goalId, TaskId taskId, AgentRole role, string workerName) => inner.AppendTaskDispatched(goalId, taskId, role, workerName);
        public void AppendWorkerProgress(GoalId goalId, long stdoutBytes, long stderrBytes, DateTimeOffset lastProgressAt) => inner.AppendWorkerProgress(goalId, stdoutBytes, stderrBytes, lastProgressAt);
        public void AppendAcceptanceResult(GoalId goalId, bool pass, IReadOnlyList<string> failures) => inner.AppendAcceptanceResult(goalId, pass, failures);
        public void AppendAcceptanceCriterionWaived(GoalId goalId, string criterion, string actor, DateTimeOffset recordedAt, string reason, string hash) => inner.AppendAcceptanceCriterionWaived(goalId, criterion, actor, recordedAt, reason, hash);
        public void AppendGoalLanded(GoalId goalId, string integrationBranch, string goalBranch) => inner.AppendGoalLanded(goalId, integrationBranch, goalBranch);
        public void AppendGoalLandedFromAncestry(GoalId goalId, string goalBranch, string branchTip, string mainSha) => inner.AppendGoalLandedFromAncestry(goalId, goalBranch, branchTip, mainSha);
        public void AppendGoalLandedFromMergeEvidence(GoalId goalId, string goalBranch, string integrateSha, string mainSha) => inner.AppendGoalLandedFromMergeEvidence(goalId, goalBranch, integrateSha, mainSha);
        public void AppendGoalEscalated(GoalId goalId, GoalLifecycleState state, string reason, string source) => inner.AppendGoalEscalated(goalId, state, reason, source);
        public void AppendCleanedUp(GoalId goalId) => inner.AppendCleanedUp(goalId);
        public void AppendProgressiveReviewGlanceReceipt(GoalId goalId, TaskId taskId, string trigger, string inputsHash, string verdict, string note, int inputTokens, int outputTokens, int totalTokens, TimeSpan wallTime, string? model, string? profile) => inner.AppendProgressiveReviewGlanceReceipt(goalId, taskId, trigger, inputsHash, verdict, note, inputTokens, outputTokens, totalTokens, wallTime, model, profile);
        public void AppendProgressiveReviewGlanceSummary(GoalId goalId, int totalGlances, int onTrack, int concern, int fundamentalMisdirection, int invalid, int totalTokens) => inner.AppendProgressiveReviewGlanceSummary(goalId, totalGlances, onTrack, concern, fundamentalMisdirection, invalid, totalTokens);
    }

    [Xunit.Fact]
    public void KernelTimelineEventsWriteAppendOnlyJsonlInOrder()
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var kernel = new AgentOrchestratorKernel(new TestClock(new DateTimeOffset(2026, 7, 8, 1, 2, 3, TimeSpan.Zero)));
            var writer = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory);
            var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
            kernel.SetEventWriter(new CheckpointingWriter(writer, () => repository.SaveAsync(kernel).GetAwaiter().GetResult()));

            var goal = kernel.CreateGoal(
                "Event stream goal",
                [new TaskSpec(TaskId.New(), "Implement event stream", AgentRole.Developer)]);
            repository.SaveAsync(kernel).GetAwaiter().GetResult();
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            var task = goal.Tasks[0];
            kernel.RecordTaskDispatch(
                goal.Id,
                task.Id,
                new TaskDispatchRecord("worker", "codex exec", root, DateTimeOffset.UtcNow));
            kernel.RecordDispatchExecutionResult(
                goal.Id,
                task.Id,
                new TaskVerificationRecord(
                    "codex exec",
                    root,
                    0,
                    "WORKER_RESULT: files: none commands: none tests: pass commit: none blockers: none model_fit: test skills: none confidence: high END_WORKER_RESULT",
                    "",
                    DateTimeOffset.UtcNow,
                    WorkerResultPresent: true));
            kernel.CompleteGoal(goal.Id, "verified");
            repository.SaveAsync(kernel).GetAwaiter().GetResult();
            writer.AppendGoalLanded(goal.Id, LandingExecutor.IntegrationBranchName, GoalWorktrees.BranchName(goal.Id));
            kernel.RequestHumanInput(
                goal.Id,
                task.Id,
                "Record prospective acceptance evidence.",
                kind: HumanWaitKind.ProspectiveAcceptanceEvidence);
            repository.SaveAsync(kernel).GetAwaiter().GetResult();

            var path = Path.Combine(workspace.GoalLifecycleEventsDirectory, $"{goal.Id.Value}.jsonl");
            var lines = File.ReadAllLines(path);

            Xunit.Assert.Equal([
                "GoalCreated",
                "task-status-transition",
                "TaskDelegated",
                "goal-status-transition",
                "task-status-transition",
                "TaskDispatched",
                "TaskVerified",
                "TaskNote",
                "TaskNote",
                "task-status-transition",
                "TaskCompleted",
                "goal-status-transition",
                "goal-status-transition",
                "GoalLifecycleDecision",
                "GoalLanded",
                "GoalEscalated"
            ], lines.Select(EventType).ToArray());
            Xunit.Assert.Equal(Enumerable.Range(0, lines.Length), lines.Select(Cursor));
            Xunit.Assert.All(lines, line => JsonDocument.Parse(line).Dispose());
            Xunit.Assert.EndsWith(Path.Combine(".orchestrator", "goal-events"), workspace.GoalLifecycleEventsDirectory);
            Xunit.Assert.False(Directory.Exists(Path.Combine(root, ".orchestrator", "events")));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public void WriterContinuesCursorWhenAppendingToExistingJsonl()
    {
        var root = CreateTempDirectory();
        try
        {
            var eventsDirectory = Path.Combine(root, ".orchestrator", "goal-events");
            Directory.CreateDirectory(eventsDirectory);
            var goalId = GoalId.New();
            var path = Path.Combine(eventsDirectory, $"{goalId.Value}.jsonl");
            File.WriteAllText(path, "{\"cursor\":0,\"eventType\":\"GoalCreated\"}" + Environment.NewLine);

            var writer = new GoalLifecycleEventWriter(eventsDirectory);
            writer.AppendCleanedUp(goalId);

            var lines = File.ReadAllLines(path);
            Xunit.Assert.Equal(2, lines.Length);
            Xunit.Assert.Equal(0, Cursor(lines[0]));
            Xunit.Assert.Equal(1, Cursor(lines[1]));
            Xunit.Assert.Equal("CleanedUp", EventType(lines[1]));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "AppendCleanedUp_schedules_provider_session_retirement_after_configured_retention")]
    public void AppendCleanedUpSchedulesProviderSessionRetirementAfterConfiguredRetention()
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var cleanedUpAt = DateTimeOffset.Parse("2026-07-19T23:30:00Z");
            var clock = new TestClock(cleanedUpAt);
            var kernel = new AgentOrchestratorKernel(clock);
            var cleanedTask = new TaskSpec(TaskId.New(), "Dispatch cleaned task", AgentRole.Developer);
            var missingSessionTask = new TaskSpec(TaskId.New(), "Dispatch without session", AgentRole.Tester);
            var liveTask = new TaskSpec(TaskId.New(), "Dispatch live task", AgentRole.Developer);
            var cleanedGoal = kernel.CreateGoal("Cleaned provider session goal", [cleanedTask, missingSessionTask]);
            var liveGoal = kernel.CreateGoal("Live provider session goal", [liveTask]);
            kernel.ActivateGoal(cleanedGoal.Id, AgentCatalog.Default().Agents);
            kernel.ActivateGoal(liveGoal.Id, AgentCatalog.Default().Agents);
            kernel.RecordTaskDispatch(cleanedGoal.Id, cleanedTask.Id, new TaskDispatchRecord(
                "codex-cli",
                "codex exec",
                root,
                cleanedUpAt.AddMinutes(-10),
                ProviderSessionId: "cleaned-session",
                WorktreeHeadSha: "abc123",
                DirtyStateHash: "dirty-hash"));
            kernel.RecordTaskDispatch(cleanedGoal.Id, missingSessionTask.Id, new TaskDispatchRecord(
                "codex-cli",
                "codex exec",
                root,
                cleanedUpAt.AddMinutes(-9),
                WorktreeHeadSha: "abc123",
                DirtyStateHash: "dirty-hash"));
            kernel.RecordTaskDispatch(liveGoal.Id, liveTask.Id, new TaskDispatchRecord(
                "codex-cli",
                "codex exec",
                root,
                cleanedUpAt.AddMinutes(-8),
                ProviderSessionId: "live-session",
                WorktreeHeadSha: "abc123",
                DirtyStateHash: "dirty-hash"));
            var writer = new GoalLifecycleEventWriter(
                workspace.GoalLifecycleEventsDirectory,
                clock,
                kernel,
                new DispatchProviderSessionRetentionOptions(TimeSpan.FromDays(3)));

            writer.AppendCleanedUp(cleanedGoal.Id);

            Xunit.Assert.Equal(
                cleanedUpAt.AddDays(3),
                cleanedTask.LastDispatch!.ProviderSessionRetiredAt);
            Xunit.Assert.Null(missingSessionTask.LastDispatch!.ProviderSessionRetiredAt);
            Xunit.Assert.Null(liveTask.LastDispatch!.ProviderSessionRetiredAt);
            Xunit.Assert.Equal("cleaned-session", cleanedTask.LastDispatch.ProviderSessionId);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public void RealLandingAndConductorEscalationAppendLifecycleEvents()
    {
        var root = CreateTempDirectory();
        try
        {
            InitializeRepository(root);
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
            var writer = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory);
            var kernel = new AgentOrchestratorKernel();
            kernel.SetEventWriter(writer);
            var landedGoal = kernel.CreateGoal(
                "Land through real service",
                [new TaskSpec(TaskId.New(), "Implement landing event", AgentRole.Developer)]);
            kernel.ActivateGoal(landedGoal.Id, AgentCatalog.Default().Agents);
            var landedTask = landedGoal.Tasks.Single();
            kernel.RecordTaskDispatch(
                landedGoal.Id,
                landedTask.Id,
                new TaskDispatchRecord("worker", "codex exec", root, DateTimeOffset.UtcNow));
            kernel.RecordDispatchExecutionResult(
                landedGoal.Id,
                landedTask.Id,
                new TaskVerificationRecord("codex exec", root, 0, "WORKER_RESULT: tests pass", "", DateTimeOffset.UtcNow));
            kernel.CompleteGoal(landedGoal.Id, "verified for landing test");
            var goalBranch = GoalWorktrees.BranchName(landedGoal.Id);
            RunGit(root, "checkout", "-b", goalBranch);
            File.WriteAllText(Path.Combine(root, "landed.txt"), "landed");
            RunGit(root, "add", "landed.txt");
            RunGit(root, "commit", "-m", "Goal work");
            RunGit(root, "checkout", "main");

            var landing = LandingExecutor.Execute(
                kernel,
                landedGoal,
                workspace,
                policy: ConductorAutonomyPolicy.Permissive,
                eventWriter: writer);

            Xunit.Assert.True(landing.MainAdvanced, landing.Message);
            Xunit.Assert.Contains("GoalLanded", EventTypes(workspace, landedGoal.Id));

            var landingEscalatedGoal = kernel.CreateGoal(
                "Escalate through real landing executor",
                [new TaskSpec(TaskId.New(), "Leave acceptance incomplete", AgentRole.Developer)]);
            kernel.ActivateGoal(landingEscalatedGoal.Id, AgentCatalog.Default().Agents);
            var escalatedGoalBranch = GoalWorktrees.BranchName(landingEscalatedGoal.Id);
            RunGit(root, "checkout", "-b", escalatedGoalBranch);
            File.WriteAllText(Path.Combine(root, "landing-escalated.txt"), "landing escalation");
            RunGit(root, "add", "landing-escalated.txt");
            RunGit(root, "commit", "-m", "Goal work that needs acceptance");
            RunGit(root, "checkout", "main");

            var landingEscalation = LandingExecutor.Execute(
                kernel,
                landingEscalatedGoal,
                workspace,
                policy: ConductorAutonomyPolicy.Permissive,
                eventWriter: writer);

            Xunit.Assert.IsType<LandingDecision.Escalate>(landingEscalation.Decision);
            Xunit.Assert.Contains("GoalEscalated", EventTypes(workspace, landingEscalatedGoal.Id));

            var escalatedGoal = kernel.CreateGoal("Escalate through real conductor");
            var driver = new ConductorDriver(
                kernel,
                workspace,
                new PassingAcceptanceVerifier(),
                AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default());

            var escalation = driver.AdvanceOnce(escalatedGoal, ConductorAutonomyPolicy.Manual);
            repository.SaveAsync(kernel).GetAwaiter().GetResult();

            Xunit.Assert.IsType<ConductorAdvanceOutcome.Escalated>(escalation.Outcome);
            Xunit.Assert.Contains("GoalEscalated", EventTypes(workspace, escalatedGoal.Id));
            using var escalationEvent = JsonDocument.Parse(File.ReadLines(
                    Path.Combine(workspace.GoalLifecycleEventsDirectory, $"{escalatedGoal.Id.Value}.jsonl"))
                .Single(line => EventType(line) == "GoalEscalated"));
            Xunit.Assert.Equal(
                Xunit.Assert.IsType<ConductorAdvanceOutcome.Escalated>(escalation.Outcome).State.ToString(),
                escalationEvent.RootElement.GetProperty("state").GetString());
            Xunit.Assert.Equal(
                escalatedGoal.Status.ToString(),
                escalationEvent.RootElement.GetProperty("status").GetString());
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public void GoalEventsCommandReplaysJsonlForPrefix()
    {
        var root = CreateTempDirectory();
        try
        {
            var eventsDirectory = Path.Combine(root, ".orchestrator", "goal-events");
            Directory.CreateDirectory(eventsDirectory);
            var goalId = GoalId.New();
            File.WriteAllLines(
                Path.Combine(eventsDirectory, $"{goalId.Value}.jsonl"),
                [
                    "{\"cursor\":0,\"eventType\":\"GoalCreated\"}",
                    "{\"cursor\":1,\"eventType\":\"TaskDelegated\"}"
                ]);

            using var output = new StringWriter();
            GoalEventsCommand.RunAsync(eventsDirectory, goalId.Value[..8], follow: false, output, cancellationToken: CancellationToken.None).GetAwaiter().GetResult();

            Xunit.Assert.Equal(
                "{\"cursor\":0,\"eventType\":\"GoalCreated\"}" + Environment.NewLine +
                "{\"cursor\":1,\"eventType\":\"TaskDelegated\"}" + Environment.NewLine,
                output.ToString());
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public void GoalEventsCliCommandReplaysJsonlForPrefix()
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            Directory.CreateDirectory(workspace.GoalLifecycleEventsDirectory);
            var goalId = GoalId.New();
            File.WriteAllText(
                Path.Combine(workspace.GoalLifecycleEventsDirectory, $"{goalId.Value}.jsonl"),
                "{\"cursor\":0,\"eventType\":\"GoalCreated\"}" + Environment.NewLine);
            var kernel = new AgentOrchestratorKernel();
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var providers = new InMemoryModelProviderRegistry([]);
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;

            var output = CaptureConsole(() => CliCommandDispatcher.ExecuteCommand(
                ["goal-events", goalId.Value[..8]],
                kernel,
                workspace,
                ref agents,
                providers,
                ref profiles,
                ref currentGoal));

            Xunit.Assert.Equal("{\"cursor\":0,\"eventType\":\"GoalCreated\"}" + Environment.NewLine, output);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public async Task GoalEventsCommandFollowsAppendedJsonl()
    {
        var root = CreateTempDirectory();
        try
        {
            var eventsDirectory = Path.Combine(root, ".orchestrator", "goal-events");
            Directory.CreateDirectory(eventsDirectory);
            var goalId = GoalId.New();
            var path = Path.Combine(eventsDirectory, $"{goalId.Value}.jsonl");
            File.WriteAllText(path, "{\"cursor\":0,\"eventType\":\"GoalCreated\"}" + Environment.NewLine);
            using var output = new StringWriter();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var followTask = GoalEventsCommand.RunAsync(eventsDirectory, goalId.Value[..8], follow: true, output, cancellationToken: cts.Token);
            await WaitUntilAsync(() => output.ToString().Contains("GoalCreated", StringComparison.Ordinal), cts.Token);
            await File.AppendAllTextAsync(path, "{\"cursor\":1,\"eventType\":\"TaskCompleted\"}" + Environment.NewLine, cts.Token);
            await WaitUntilAsync(() => output.ToString().Contains("TaskCompleted", StringComparison.Ordinal), cts.Token);
            cts.Cancel();

            await Xunit.Assert.ThrowsAnyAsync<OperationCanceledException>(() => followTask);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public async Task GoalEventsCommandFollowsJsonlCreatedAfterStartup()
    {
        var root = CreateTempDirectory();
        try
        {
            var eventsDirectory = Path.Combine(root, ".orchestrator", "goal-events");
            var goalId = GoalId.New();
            var path = Path.Combine(eventsDirectory, $"{goalId.Value}.jsonl");
            using var output = new StringWriter();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var followTask = GoalEventsCommand.RunAsync(eventsDirectory, goalId.Value[..8], follow: true, output, cancellationToken: cts.Token);
            Directory.CreateDirectory(eventsDirectory);
            await File.WriteAllTextAsync(path, "{\"cursor\":0,\"eventType\":\"GoalCreated\"}" + Environment.NewLine, cts.Token);
            await WaitUntilAsync(() => output.ToString().Contains("GoalCreated", StringComparison.Ordinal), cts.Token);
            cts.Cancel();

            await Xunit.Assert.ThrowsAnyAsync<OperationCanceledException>(() => followTask);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Xunit.Fact]
    public async Task GoalEventsFollowStartupBypassesPersistentStateRunnerAndAllowsConcurrentWriter()
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            Directory.CreateDirectory(workspace.GoalLifecycleEventsDirectory);
            var goalId = GoalId.New();
            var path = Path.Combine(workspace.GoalLifecycleEventsDirectory, $"{goalId.Value}.jsonl");
            await File.WriteAllTextAsync(path, "{\"cursor\":0,\"eventType\":\"GoalCreated\"}" + Environment.NewLine);

            using var process = StartAppCliProcess(root, ["goal-events", goalId.Value[..8], "--follow"]);
            try
            {
                await ReadLineContainingAsync(process.StandardOutput, "GoalCreated", TimeSpan.FromSeconds(5));
                Xunit.Assert.False(File.Exists(workspace.SqliteStatePath));

                await WriteStateAsync(workspace.SqliteStatePath, "Concurrent writer while follow is replaying")
                    .WaitAsync(TimeSpan.FromSeconds(5));

                await File.AppendAllTextAsync(path, "{\"cursor\":1,\"eventType\":\"TaskCompleted\"}" + Environment.NewLine);
                await ReadLineContainingAsync(process.StandardOutput, "TaskCompleted", TimeSpan.FromSeconds(5));

                await WriteStateAsync(workspace.SqliteStatePath, "Concurrent writer while follow is tailing")
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
            }
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private static string EventType(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.GetProperty("eventType").GetString()!;
    }

    private static int Cursor(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.GetProperty("cursor").GetInt32();
    }

    private static string[] EventTypes(OrchestratorWorkspace workspace, GoalId goalId) =>
        File.ReadAllLines(Path.Combine(workspace.GoalLifecycleEventsDirectory, $"{goalId.Value}.jsonl"))
            .Select(EventType)
            .ToArray();

    private static void InitializeRepository(string root)
    {
        RunGit(root, "init", "-b", "main");
        RunGit(root, "config", "user.email", "tests@example.invalid");
        RunGit(root, "config", "user.name", "Tests");
        File.WriteAllText(Path.Combine(root, "README.md"), "initial");
        RunGit(root, "add", "README.md");
        RunGit(root, "commit", "-m", "Initial");
    }

    private static void RunGit(string workingDirectory, params string[] args)
    {
        var result = GitCli.Run(workingDirectory, args);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {result.Error}");
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(50, cancellationToken);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "mcg-goal-events-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static Process StartAppCliProcess(string workingDirectory, IReadOnlyList<string> args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        startInfo.EnvironmentVariables[OrchestratorWorkspace.RepoRootEnvironmentVariable] = workingDirectory;
        startInfo.EnvironmentVariables[DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable] =
            Path.Combine(workingDirectory, ".orchestrator", "test-dotnet");
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Mcg.AgentOrchestrator.App.dll"));
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start app CLI.");
    }

    private static async Task<string> ReadLineContainingAsync(
        StreamReader reader,
        string expected,
        TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (true)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                throw new InvalidOperationException($"CLI exited before writing '{expected}'.");
            }

            if (line.Contains(expected, StringComparison.Ordinal))
            {
                return line;
            }
        }
    }

    private static async Task WriteStateAsync(string statePath, string objective)
    {
        var repository = CreateMigratedStateRepository(statePath);
        await repository.TransactAsync((kernel, _) =>
        {
            kernel.CreateGoal(objective);
            return Task.FromResult((true, true));
        });
    }

    private static string CaptureConsole(Action action)
    {
        return AsyncLocalConsoleRouter.Capture(action);
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class TestClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }

    private sealed class PassingAcceptanceVerifier : IGoalAcceptanceVerifier
    {
        public Task<AcceptanceVerificationResult> RunOwnedAsync(
            string worktreePath,
            GoalId? goalId,
            IReadOnlyList<string>? changedFiles,
            int? stableSlotIndex,
            DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) =>
            Task.FromResult(new AcceptanceVerificationResult(true, false, 0, "ok"));

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(
            string worktreePath,
            GoalId? goalId,
            string request,
            IAcceptanceFocusedVerificationOwner executionOwner,
            int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null,
            bool runBaselineArm = false) =>
            Task.FromResult(new FocusedEvidenceRunResult(
                request,
                Accepted: true,
                Passed: true,
                Summary: "focused evidence passed",
                Checks: []));
    }
}
