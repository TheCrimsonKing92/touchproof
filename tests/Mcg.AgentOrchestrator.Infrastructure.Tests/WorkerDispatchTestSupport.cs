using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.CostControl;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.SubscriptionPlanning;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Core.Conductor;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

public abstract partial class WorkerDispatchTestSupport
{
    private static readonly string SeededRepositoryFactoryRoot = CreateSeededRepositoryFactoryRoot();
    private static int _seededRepositoryDirectoryOrdinal;
    private static readonly WorkerDispatchTestsSeededRepositoryFactory SeededDispatchRepositories =
        new(
            AllocateSeededRepositoryDirectory,
            SeedDispatchRepositoryTemplate,
            SeededRepositoryFactoryRoot);

    private static string CreateSeededRepositoryFactoryRoot()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"seeded-repository-factory-{Environment.ProcessId:x}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string AllocateSeededRepositoryDirectory()
    {
        var ordinal = Interlocked.Increment(ref _seededRepositoryDirectoryOrdinal);
        var path = Path.Combine(SeededRepositoryFactoryRoot, $"owned-{ordinal}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    protected static string CreateTempDirectory()
    {
        var path = InfrastructureTestSupport.CreateTempDirectory();
        SeedLocalSkillCatalog(path);
        SeedLocalSkillCatalog(Path.Combine(path, "repo"));
        return path;
    }

protected static AgentDefinition TestSubscriptionAgent(string id, string name, AgentRole role) =>
    new(
        new AgentId(id),
        name,
        role,
        new ModelProfile("Test", "test-model", ModelCapability.Text, SubscriptionMode.ApiKey),
        ExecutionPolicy: AgentExecutionPolicy.SubscriptionOnly,
        Subscription: new SubscriptionLaunchProfile("test-subscription", "test-model", "low"));

protected static void CompleteResearcherArtifact(
    AgentOrchestratorKernel kernel,
    Goal goal,
    string? research = null)
{
    var researcher = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Researcher);
    var artifactRoot = CreateTempDirectory();
    var outputPath = Path.Combine(artifactRoot, "researcher.out.log");
    File.WriteAllText(outputPath, research ?? ResearcherContractFixture());
    var result = ResearcherOutputContract.Resolve(File.ReadAllText(outputPath));
    var diagnostic = string.Empty;
    if (!result.Succeeded ||
        result.Research is null ||
        !ResearcherOutputContract.TryPersistDurableReceipt(
            outputPath,
            result.Research,
            out diagnostic))
    {
        throw new InvalidOperationException(
            $"Could not create the Researcher test artifact: {result.Diagnostic ?? diagnostic}");
    }

    kernel.RecordTaskVerification(
        goal.Id,
        researcher.Id,
        new TaskVerificationRecord(
            "researcher fixture",
            artifactRoot,
            0,
            "Researcher fixture completed with a durable artifact.",
            string.Empty,
            DateTimeOffset.UtcNow,
            StandardOutputPath: outputPath));
}

protected static void CompletePlannerArtifact(
    AgentOrchestratorKernel kernel,
    Goal goal,
    string? plan = null)
{
    var planner = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Planner);
    var artifactRoot = CreateTempDirectory();
    File.WriteAllText(Path.Combine(artifactRoot, "seed.txt"), "seed");
    var outputPath = Path.Combine(artifactRoot, "planner.out.log");
    plan ??= PlannerContractPlanFixture();
    File.WriteAllText(outputPath, "Planner fixture completed.");
    if (!PlannerOutputContract.TryPersistDurableReceipt(
            outputPath,
            outputPath,
            plan,
            out var diagnostic))
    {
        throw new InvalidOperationException($"Could not create the Planner test artifact: {diagnostic}");
    }

    kernel.RecordTaskVerification(
        goal.Id,
        planner.Id,
        new TaskVerificationRecord(
            "planner fixture",
            artifactRoot,
            0,
            "Planner fixture completed with a durable artifact.",
            string.Empty,
            DateTimeOffset.UtcNow,
            StandardOutputPath: outputPath));
}

protected static void CompleteResearcherAndPlannerArtifacts(
    AgentOrchestratorKernel kernel,
    Goal goal,
    string? research = null,
    string? plan = null)
{
    CompleteResearcherArtifact(kernel, goal, research);
    CompletePlannerArtifact(kernel, goal, plan);
}



























































































































    protected static TaskBrief CreateBudgetBrief(params string[] lines)
{
    return new TaskBrief(
        new GoalId("goal123456789"),
        new TaskId("task123456789"),
        AgentRole.Developer,
        "Developer: budget",
        string.Join(Environment.NewLine, lines));
}

    protected static ProcessStartInfo CreateSandboxStartInfo(string workingDirectory)
{
    var startInfo = new ProcessStartInfo
    {
        FileName = WorkerShell.Executable,
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    startInfo.Environment.Remove("ANTHROPIC_API_KEY");
    startInfo.Environment.Remove("CLAUDE_CONFIG_DIR");
    return startInfo;
}

    protected static TaskDispatchRecord ReopenTaskWithRecoverableDispatchLimit(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task)
{
    var previousDispatch = new TaskDispatchRecord(
        "previous-worker",
        "previous command",
        "C:\\repo",
        DateTimeOffset.Parse("2026-06-01T15:00:00Z"),
        "OpenAI",
        AgentCatalog.OpenAiSubscriptionModelAlias,
        "high",
        TaskComplexity.Simple,
        123,
        WorkerProviderKind: ProviderKind.OpenAICodexCli);
    kernel.RecordTaskDispatch(goal.Id, task.Id, previousDispatch);
    kernel.RecordDispatchExecutionResult(goal.Id, task.Id, new TaskVerificationRecord(
        previousDispatch.Command,
        previousDispatch.WorkingDirectory,
        1,
        string.Empty,
        "ERROR: You've hit your usage limit. Visit https://chatgpt.com/codex/settings/usage to purchase more credits or try again at 4:58 PM.",
        DateTimeOffset.Parse("2026-06-01T15:01:00Z")));
    return previousDispatch;
}

    protected static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Task, TaskProcessRecord Process) CreateRecordedDispatch(
        string root,
        IClock clock,
        AgentRole role = AgentRole.Developer)
{
    Directory.CreateDirectory(root);
    var logs = Path.Combine(root, "logs");
    Directory.CreateDirectory(logs);
    var stdout = Path.Combine(logs, $"{role}.out.log");
    var stderr = Path.Combine(logs, $"{role}.err.log");
    var exit = Path.Combine(logs, $"{role}.exit.txt");
    File.WriteAllText(stdout, string.Empty);
    File.WriteAllText(stderr, string.Empty);

    var kernel = new AgentOrchestratorKernel();
    var taskSpec = new TaskSpec(TaskId.New(), $"{role} task.", role);
    var goal = kernel.CreateGoal("Dispatch state surface goal", [taskSpec]);
    var agent = new AgentDefinition(
        new AgentId(role.ToString().ToLowerInvariant()),
        role.ToString(),
        role,
        new ModelProfile("OpenAI", AgentCatalog.OpenAiSubscriptionModelAlias, ModelCapability.Text, SubscriptionMode.ApiKey));
    kernel.ActivateGoal(goal.Id, [agent]);
    var task = goal.Tasks.Single(candidate => candidate.RequiredRole == role);
    kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("codex-cli", "codex exec prompt", root, clock.UtcNow));
    var process = new TaskProcessRecord(111, "codex exec prompt", root, stdout, stderr, exit, clock.UtcNow, null, null, OwnedProcessIds: [111]);
    kernel.RecordTaskProcessStarted(goal.Id, task.Id, process);
    return (kernel, goal, task, process);
}

    protected static DispatchStateSurface CreateStateSurface(
        IClock clock,
        IReadOnlyCollection<int> livePids,
        IReadOnlyDictionary<int, string> commandLines) =>
        new(
            clock,
            isProcessAlive: livePids.Contains,
            readCommandLines: pids => pids
                .Distinct()
                .Where(commandLines.ContainsKey)
                .ToDictionary(pid => pid, pid => commandLines[pid]),
            readProcessIdentity: pid => pid > 0
                ? (clock.UtcNow, $@"C:\workers\worker-{pid}.exe")
                : null);

    protected static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Task, TaskProcessRecord Process) CreateCompletedGoalWorktreeDispatch(
        string root,
        AgentRole role,
        string standardOutput,
        string standardError,
        IClock clock,
        Action<string>? mutateWorktree = null,
        string? taskDescription = null,
        string? verificationPlan = null,
        bool sandboxLowIntegrity = false,
        string workerName = "codex-cli",
        string command = "codex exec prompt",
        ProviderKind workerProviderKind = ProviderKind.Unknown,
        string? providerName = null,
        bool includePlannerContract = true,
        int? childExitCode = null)
{
    var kernel = new AgentOrchestratorKernel();
    var taskSpec = new TaskSpec(TaskId.New(), taskDescription ?? $"{role} task.", role, verificationPlan);
    var priorResearcher = role == AgentRole.Planner
        ? new TaskSpec(TaskId.New(), "Research the dispatch fixture.", AgentRole.Researcher)
        : null;
    var goal = kernel.CreateGoal("Dispatch evidence goal",
        priorResearcher is null ? [taskSpec] : [priorResearcher, taskSpec]);
    var agent = new AgentDefinition(
        new AgentId(role.ToString().ToLowerInvariant()),
        role.ToString(),
        role,
        new ModelProfile("OpenAI", AgentCatalog.OpenAiSubscriptionModelAlias, ModelCapability.Text, SubscriptionMode.ApiKey));
    var agents = priorResearcher is null
        ? new[] { agent }
        : new[] { agent, new AgentDefinition(new AgentId("researcher-fixture"), "Researcher fixture",
            AgentRole.Researcher, agent.Model) };
    kernel.ActivateGoal(goal.Id, agents);
    if (priorResearcher is not null)
    {
        kernel.ReportTaskProgress(goal.Id, priorResearcher.Id, WorkTaskStatus.Completed, "Fixture research complete.");
    }

    var worktree = GoalWorktrees.Ensure(root, goal.Id);
    mutateWorktree?.Invoke(worktree);
    if (role == AgentRole.Planner &&
        includePlannerContract &&
        !PlannerOutputContract.TryValidate(standardOutput, out _, out _))
    {
        standardOutput = PlannerContractPlanFixture() + Environment.NewLine + standardOutput;
    }

    if (standardOutput.Contains("{commit}", StringComparison.Ordinal) ||
        standardError.Contains("{commit}", StringComparison.Ordinal))
    {
        // These tiny fixture repositories use git's default seven-character abbreviation.
        var head = InfrastructureTestSupport.TryReadGitHeadInProcess(worktree, out var fullHead) && fullHead is not null
            ? fullHead[..7]
            : ReadGit(worktree, ["rev-parse", "--short", "HEAD"]);
        standardOutput = standardOutput.Replace("{commit}", head, StringComparison.Ordinal);
        standardError = standardError.Replace("{commit}", head, StringComparison.Ordinal);
    }

    var logs = Path.Combine(root, "logs");
    Directory.CreateDirectory(logs);
    var stdout = Path.Combine(logs, $"{role}.out.log");
    var stderr = Path.Combine(logs, $"{role}.err.log");
    var exit = Path.Combine(logs, $"{role}.exit.txt");
    var childExit = childExitCode is null ? null : Path.Combine(logs, $"{role}.child-exit.json");
    File.WriteAllText(stdout, standardOutput);
    File.WriteAllText(stderr, standardError);
    File.WriteAllText(exit, "0");
    if (childExit is not null)
    {
        File.WriteAllText(
            childExit,
            JsonSerializer.Serialize(
                new DispatchProcessHost.DispatchChildExitRecord(888888, childExitCode!.Value, clock.UtcNow),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    var task = goal.Tasks.Single(candidate => candidate.RequiredRole == role);
    kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord(
        workerName,
        command,
        worktree,
        clock.UtcNow,
        providerName,
        SandboxLowIntegrity: sandboxLowIntegrity,
        WorkerProviderKind: workerProviderKind));
    var process = new TaskProcessRecord(
        999999,
        command,
        worktree,
        stdout,
        stderr,
        exit,
        clock.UtcNow,
        null,
        null,
        ChildExitRecordPath: childExit);
    kernel.RecordTaskProcessStarted(goal.Id, task.Id, process);
    return (kernel, goal, task, process);
}

    protected static void WriteHeartbeat(
    TaskProcessRecord process,
    DateTimeOffset lastObservedAt,
    DateTimeOffset lastProgressAt,
    string state,
    long stdoutBytes,
    long stderrBytes,
    int? childPid = 888888,
    long? ownedCpuMs = null,
    IReadOnlyList<int>? ownedPids = null,
    bool exitFileExists = false)
{
    var childPidJson = childPid.HasValue ? childPid.Value.ToString() : "null";
    var ownedCpuMsJson = ownedCpuMs.HasValue ? $",\"ownedCpuMs\":{ownedCpuMs.Value}" : string.Empty;
    var ownedPidsJson = ownedPids is { Count: > 0 }
        ? string.Join(",", ownedPids)
        : string.Empty;
    var identityPids = (ownedPids ?? [])
        .Concat(childPid is > 0 ? [childPid.Value] : [])
        .Concat(process.ProcessId > 0 ? [process.ProcessId] : [])
        .Distinct()
        .ToArray();
    var ownedProcessIdentitiesJson = string.Join(",", identityPids.Select(pid =>
        $"{{\"processId\":{pid},\"startedAt\":\"{process.StartedAt:O}\",\"imagePath\":\"C:\\\\workers\\\\worker-{pid}.exe\"}}"));
    var exitFileExistsJson = exitFileExists ? "true" : "false";
    File.WriteAllText(
        BackgroundDispatchRunner.GetHeartbeatPath(process),
        "{" +
        $"\"pid\":{process.ProcessId}," +
        $"\"childPid\":{childPidJson}," +
        $"\"ownedPids\":[{ownedPidsJson}]," +
        $"\"ownedProcessIdentities\":[{ownedProcessIdentitiesJson}]," +
        $"\"startedAt\":\"{process.StartedAt:O}\"," +
        $"\"lastObservedAt\":\"{lastObservedAt:O}\"," +
        $"\"lastProgressAt\":\"{lastProgressAt:O}\"," +
        $"\"state\":\"{state}\"," +
        $"\"stdoutBytes\":{stdoutBytes}," +
        $"\"stderrBytes\":{stderrBytes}," +
        $"\"exitFileExists\":{exitFileExistsJson}" +
        ownedCpuMsJson +
        "}");
}

    // Clears the operator's MCG_WORKER_SANDBOX for the duration of a test so dispatch-mode assertions
    // are hermetic — WorkerProfileDispatcher reads WorkerSandboxOptions.FromEnvironment(), so a test
    // asserting the default (workspace-write) sandbox mode would otherwise fail when the suite is run
    // under `conduct`/acceptance with MCG_WORKER_SANDBOX=1 set. Restores the prior value on dispose.
    protected static WorkerSandboxEnvRestore ClearWorkerSandboxEnv()
    {
        var previous = Environment.GetEnvironmentVariable(WorkerSandboxOptions.EnabledVariable);
        Environment.SetEnvironmentVariable(WorkerSandboxOptions.EnabledVariable, null);
        return new WorkerSandboxEnvRestore(previous);
    }

    protected sealed class WorkerSandboxEnvRestore(string? previous) : IDisposable
    {
        public void Dispose() =>
            Environment.SetEnvironmentVariable(WorkerSandboxOptions.EnabledVariable, previous);
    }

    protected static AgentDefinition SubscriptionPlannerAgent(string id, string name) => new(
        new AgentId(id),
        name,
        AgentRole.Planner,
        new ModelProfile("OpenAI", AgentCatalog.OpenAiSubscriptionModelAlias, ModelCapability.Text, SubscriptionMode.ApiKey, "medium"),
        ExecutionPolicy: AgentExecutionPolicy.SubscriptionOnly,
        Subscription: new SubscriptionLaunchProfile("codex-cli", AgentCatalog.OpenAiSubscriptionModelAlias, "low"));

    protected static AgentDefinition SubscriptionDeveloperAgent() => new(
        new AgentId("developer"),
        "Developer",
        AgentRole.Developer,
        new ModelProfile("OpenAI", AgentCatalog.OpenAiSubscriptionModelAlias, ModelCapability.Text, SubscriptionMode.ApiKey, "medium"),
        ExecutionPolicy: AgentExecutionPolicy.SubscriptionOnly,
        Subscription: new SubscriptionLaunchProfile("codex-cli", AgentCatalog.OpenAiSubscriptionModelAlias, "low"));

    protected static bool RealClaudeLauncherExists(string executable) =>
        executable.Equals("claude", StringComparison.OrdinalIgnoreCase);

    protected static WorkerProfileCatalog DispatchTestProfiles() => new(
    [
        new WorkerProfile(
            "codex-cli",
            "codex exec --skip-git-repo-check --model {subscriptionModelName} -c model_reasoning_effort={subscriptionReasoningEffort} --sandbox {sandboxMode} --cd {workingDirectory}"),
        new WorkerProfile(
            "claude-cli",
            "claude --model {subscriptionModelName} --permission-mode {permissionMode}")
    ]);

    protected static AgentOrchestratorKernel WithGoalStatus(
        AgentOrchestratorKernel kernel,
        GoalId goalId,
        GoalStatus status)
    {
        var snapshot = kernel.ExportSnapshot();
        return AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals
                .Select(goal => goal.Id == goalId.Value ? goal with { Status = status } : goal)
                .ToArray()
        });
    }

    protected static string CreateSeededDispatchRepository() =>
        SeededDispatchRepositories.Create().PublishedIdentity.RepositoryPath;

    protected static void StagePlannerCitationFixtures(string workingDirectory, params string[] paths)
    {
        ReadGit(workingDirectory, ["init", "--quiet"]);
        ReadGit(workingDirectory, ["add", "--", .. paths]);
    }

    private sealed record PreparedDispatchCommit(string Root, string BaseCommit, string Head);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (string Path, string Content, string Message), Lazy<PreparedDispatchCommit>> PreparedDispatchCommits = new();

    // Only for setup on a fresh seeded worktree. Live commit-sequence tests keep RunGit.
    protected static void CopyPreparedDispatchCommit(
        string worktree, string relativePath, string content, string message = "Feature")
    {
        var template = PreparedDispatchCommits.GetOrAdd((relativePath, content, message), key => new(() =>
        {
            var root = CreateSeededDispatchRepository();
            if (!InfrastructureTestSupport.TryReadGitHeadInProcess(root, out var baseCommit) || baseCommit is null)
                throw new InvalidOperationException("Prepared dispatch repository has no seed commit.");
            var file = Path.Combine(root, key.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, key.Content);
            var commitTime = DateTimeOffset.Parse("2026-06-02T12:01:00Z");
            RunGit(root, ["add", "-A"], commitTime);
            RunGit(root, ["commit", "-m", key.Message], commitTime);
            if (!InfrastructureTestSupport.TryReadGitHeadInProcess(root, out var head) || head is null)
                throw new InvalidOperationException("Prepared dispatch repository has no committed change.");
            return new PreparedDispatchCommit(root, baseCommit, head);
        })).Value;

        if (!InfrastructureTestSupport.TryReadGitHeadInProcess(worktree, out var startingHead) ||
            startingHead != template.BaseCommit)
            throw new InvalidOperationException("Prepared dispatch change requires the original seed commit.");

        var pointer = File.ReadAllText(Path.Combine(worktree, ".git")).Trim();
        if (!pointer.StartsWith("gitdir: ", StringComparison.Ordinal))
            throw new InvalidOperationException("Prepared dispatch change requires a linked goal worktree.");
        var gitDirectory = Path.GetFullPath(pointer[8..], worktree);
        var commonDirectory = Path.GetFullPath(
            File.ReadAllText(Path.Combine(gitDirectory, "commondir")).Trim(), gitDirectory);
        var headReference = File.ReadAllText(Path.Combine(gitDirectory, "HEAD")).Trim();
        if (!headReference.StartsWith("ref: refs/heads/goal/", StringComparison.Ordinal))
            throw new InvalidOperationException("Prepared dispatch change requires a goal branch.");

        // Import the real, once-created commit without replacing the worktree's git pointer
        // or the common repository's configuration, branch identities, hooks, or other refs.
        var objects = Path.Combine(template.Root, ".git", "objects");
        foreach (var source in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(commonDirectory, "objects", Path.GetRelativePath(objects, source));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!File.Exists(destination))
                File.Copy(source, destination);
        }
        var destinationFile = Path.Combine(worktree, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
        File.Copy(Path.Combine(template.Root, relativePath), destinationFile);
        File.Copy(Path.Combine(template.Root, ".git", "index"), Path.Combine(gitDirectory, "index"), overwrite: true);
        var branch = Path.Combine(commonDirectory, headReference[5..]);
        Directory.CreateDirectory(Path.GetDirectoryName(branch)!);
        File.WriteAllText(branch, template.Head + "\n");
    }

private static void SeedDispatchRepositoryTemplate(string root)
{
    File.WriteAllText(Path.Combine(root, "seed.txt"), "seed");
    WriteSkill(root, "dotnet-windows-build-hygiene");
    WriteSkill(root, "orchestrator-dogfood");
    WriteSkill(root, "orchestrator-worker-verification");
    WriteSkill(root, "aspnet-core");
    WriteSkill(root, "playwright");
    WriteSkill(root, "skill-authoring");
    WriteSkill(root, "research-evidence");
    WriteSkill(root, "criterion-ownership-planning");
    WriteSkill(root, "systematic-debugging");
    WriteSkill(root, "verification-before-completion");
}

    protected static void RunGit(string workingDirectory, string[] arguments, DateTimeOffset commitTime)
        => WorkerDispatchTestsSeededRepositoryFactory.RunFixtureGit(
            workingDirectory,
            arguments,
            commitTime);


protected static string ReadGit(string workingDirectory, string[] arguments)
{
    var result = InfrastructureTestSupport.RunGitProbe(workingDirectory, arguments);
    InfrastructureTestSupport.RequireCompleteGitOutput(result);
    if (!result.Succeeded)
    {
        throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed with exit {result.ExitCode}: {result.StandardError}; {result}");
    }

    return result.StandardOutput.Trim();
}

protected static (int ExitCode, string StandardOutput, string StandardError) RunPowerShellCommand(string workingDirectory, string command)
{
    // Resolve the PowerShell host the same way production dispatch does (pwsh-preferred, with the
    // Windows-only -ExecutionPolicy), so this smoke runs natively on Linux instead of resolving
    // powershell.exe via WSL interop against a Linux working directory.
    var startInfo = new ProcessStartInfo
    {
        FileName = WorkerShell.Executable,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
        WorkingDirectory = workingDirectory
    };
    foreach (var argument in WorkerShell.BaseArguments())
    {
        startInfo.ArgumentList.Add(argument);
    }

    startInfo.ArgumentList.Add(command);

    using var process = Process.Start(startInfo)
        ?? throw new InvalidOperationException("Failed to start PowerShell.");
    var output = process.StandardOutput.ReadToEnd();
    var error = process.StandardError.ReadToEnd();
    process.WaitForExit(60000);

    return (process.ExitCode, output, error);
}

protected static void WriteDispatchArtifact(string logsRoot, string prefix, string suffix, string content, DateTime lastWriteTime)
{
    var path = Path.Combine(logsRoot, prefix + suffix);
    File.WriteAllText(path, content);
    File.SetLastWriteTime(path, lastWriteTime);
}

protected static string FindRepositoryFile(params string[] relativeSegments)
{
    var repositoryRoot = InfrastructureTestSupport.FindRepositoryRoot();
    var candidate = Path.Combine(new[] { repositoryRoot }.Concat(relativeSegments).ToArray());
    if (File.Exists(candidate))
    {
        return candidate;
    }

    throw new FileNotFoundException($"Could not find repository file '{Path.Combine(relativeSegments)}'.");
}

protected static string WorkerResultBlock(
    string files,
    string commands,
    string tests,
    string commit = "{commit}",
    string blockers = "none",
    string modelFit = "OpenAI/gpt-5.5 - adequate - test worker fixture.", // Deliberate fixture text pins historical/parser behavior independently of the live catalog.
    string skills = "dotnet-windows-build-hygiene",
    string confidence = "high")
{
    return $"""
        WORKER_RESULT:
        files: {files}
        commands: {commands}
        tests: {tests}
        commit: {commit}
        blockers: {blockers}
        model_fit: {modelFit}
        skills: {skills}
        confidence: {confidence}
        END_WORKER_RESULT
        """;
}

internal static string PlannerContractPlanFixture() =>
    """
    ## Premise validity
    The premise is valid because the named source seams were inspected in the fixture repository and the task can be completed without inventing missing dependencies or external behavior.

    ## Acceptance criteria mapping
    1. Map the requested behavior to captured output, map completion to a deterministic gate, and map downstream use to the generated context artifact with exact-content assertions.

    ## Target seams and symbols
    Inspect repository evidence `./seed.txt`, `PlannerOutputContract.Resolve`, and `WorkerArtifactWriter.BuildPriorTaskEvidence`; these backticked citations identify the concrete implementation seams without guessing a nonexistent target file.

    ## Ownership and lifecycle
    The dispatch completion boundary owns validation, the verification stdout log owns durable evidence, and context generation owns the downstream task-scoped copy for its dispatch lifecycle.

    ## External and edge contracts
    Missing, invalid, oversized, or unreadable artifacts fail explicitly before downstream dispatch; no external provider-private path or truncated summary substitutes for the complete plan.

    ## New files
    No files are created.

    ## Integration seams
    Validate after captured output is available, then record task verification, then build the next role context from that verified result before implementation begins.

    ## Verification commands and classes
    TEST-VERIFIABLE: run the backticked `Invoke-WorkerBuildCheck.ps1` command and focused Planner contract tests covering success, repair failure, downstream mapping, and clean state.

    ## Risks and stop conditions
    Stop when any required section is absent, a cited external plan is unreadable or oversized, durable capture fails, or exact downstream content cannot be proven by the fixture.
    """;

internal const string PlannerContractAcceptanceMappingBody =
    "1. Map the requested behavior to captured output, map completion to a deterministic gate, and map downstream use to the generated context artifact with exact-content assertions.";

internal static string Planner05cfd4daAcceptanceMappingFixture() =>
    """
    ## Acceptance criteria mapping

    - Add equivalent exports to `mcg-orchestrator.sh`.
    - Update comments in both launchers to state whole-tree scope, including build and gate descendants.
    - Preserve the Windows values; no Windows before/after timing test is required unless values change.
    - Verify both launchers contain the same four names and values.
    """;

internal static string Planner05cfd4daAcceptanceMappingBody()
{
    var fixture = Planner05cfd4daAcceptanceMappingFixture().ReplaceLineEndings("\n");
    return fixture[(fixture.IndexOf("\n\n", StringComparison.Ordinal) + 2)..];
}

internal static string PlannerPlanWithoutSemanticMarkers() =>
    PlannerContractPlanFixture().Replace(
        "The premise is valid because the named source seams were inspected in the fixture repository and the task can be completed without inventing missing dependencies or external behavior.",
        "The two launcher scripts already export the four requested names, and the repository evidence establishes the concrete implementation seams without inventing dependencies. " +
            "The implementation can preserve the Windows values while bringing the shell launcher into parity and checking exact names and values in focused tests.",
        StringComparison.Ordinal).Replace(
        "The dispatch completion boundary owns validation, the verification stdout log owns durable evidence, and context generation owns the downstream task-scoped copy for its dispatch lifecycle.",
        "Dispatch completion is responsible for validation, verification stdout retains durable evidence, and context generation supplies the task-scoped copy throughout its use.",
        StringComparison.Ordinal).Replace(
        "Missing, invalid, oversized, or unreadable artifacts fail explicitly before downstream dispatch; no external provider-private path or truncated summary substitutes for the complete plan.",
        "- `codex-egress-proxy` and `firewall-setup` become unrecognized commands; this is intentional.\n- No surviving command output, exit behavior, dispatch path, or persistent-state behavior may change.",
        StringComparison.Ordinal).Replace(
        "Validate after captured output is available, then record task verification, then build the next role context from that verified result before implementation begins.",
        "Validation produces a durable receipt; context generation consumes that receipt while implementation uses its exact content.",
        StringComparison.Ordinal).Replace(
        "Stop when any required section is absent, a cited external plan is unreadable or oversized, durable capture fails, or exact downstream content cannot be proven by the fixture.",
        "Abort the slice when a required section is absent, a cited plan cannot be read, durable capture fails, or exact downstream content cannot be proven by the fixture.",
        StringComparison.Ordinal);

internal static string ResearcherContractFixture() =>
    """
    ## Current source findings
    CURRENT-SOURCE-RESEARCH-9182. The current source uses captured stdout logs as the durable cross-process evidence surface, with deterministic validation before task completion.

    ## Prior goal evidence
    Prior goal verification records retain stdout paths and completion status, so later stages can resolve a complete artifact without relying on provider-private session state.

    ## Upstream capabilities
    The existing worker artifact writer can materialize validated receipts into task-scoped context files; no new database or parallel retention clock is required.

    ## Likely seams and risks
    Likely seams are dispatch completion, preflight dependency checks, context generation, and task brief injection. Risks include silent truncation, legacy graph deadlock, and retry-history eviction.
    """;

protected static string SandboxPrepCompleteEvent()
{
    return """
        {"event":"sandbox-prep","phase":"complete","timestamp":"2026-06-02T12:00:01.0000000Z","startedAt":"2026-06-02T12:00:00.0000000Z","workingDirectory":"test","elapsedMs":1}
        """;
}

protected static void WriteSkill(string workingDirectory, string skillName, string? text = null)
{
    var directory = Path.Combine(workingDirectory, ".agents", "skills", skillName);
    Directory.CreateDirectory(directory);
    File.WriteAllText(
        Path.Combine(directory, "SKILL.md"),
        (text ?? $"""
        ---
        name: {skillName}
        description: Test skill fixture.
        ---

        # {skillName}
        """).ReplaceLineEndings("\r\n"));
}

    protected static void WaitForExitFile(string path)
{
    var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
    while (!File.Exists(path) && DateTimeOffset.UtcNow < deadline)
    {
        Thread.Sleep(50);
    }

    if (!File.Exists(path))
    {
        throw new TimeoutException($"Timed out waiting for exit file '{path}'.");
    }
}

    protected static void WaitUntil(Func<bool> condition, TimeSpan timeout)
{
    var deadline = DateTimeOffset.UtcNow.Add(timeout);
    while (!condition() && DateTimeOffset.UtcNow < deadline)
    {
        Thread.Sleep(50);
    }

    if (!condition())
    {
        throw new TimeoutException("Timed out waiting for test condition.");
    }
}

    protected sealed class TestClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }

    protected sealed class MutableClock(DateTimeOffset utcNow) : IClock
    {
        private DateTimeOffset _utcNow = utcNow;

        public DateTimeOffset UtcNow => _utcNow;

        public void Advance() => _utcNow = _utcNow.AddSeconds(1);

        public void Advance(TimeSpan elapsed) => _utcNow = _utcNow.Add(elapsed);
    }

    protected sealed class CaptureDiagnosticWriter : IDispatchDiagnosticWriter
    {
        public List<DispatchDiagnosticRecord> Records { get; } = [];
        public void WriteRecord(DispatchDiagnosticRecord record) => Records.Add(record);
    }

    private protected sealed class WorkerDispatchRecordingIntegrityLabeler(IntegrityLabelState queryState, bool setResult = true) : IWorkerIntegrityLabeler
    {
        public List<(string Path, string Level, bool Recursive)> SetCalls { get; } = [];

        public IntegrityLabelState Query(string path) => queryState;

        public bool SetIntegrity(string path, string level, bool recursive)
        {
            SetCalls.Add((path, level, recursive));
            return setResult;
        }
    }

    protected sealed class ThrowingDiagnosticWriter : IDispatchDiagnosticWriter
    {
        public void WriteRecord(DispatchDiagnosticRecord record) =>
            throw new InvalidOperationException("Diagnostic writer failure (test-injected).");
    }
protected static FixtureIsolatedDotnetRootScope UseFixtureIsolatedDotnetRoot()
{
    return new FixtureIsolatedDotnetRootScope(
        Path.Combine(
            Path.GetTempPath(),
            $"{DotnetBuildEnvironmentManager.RootDirectoryName}-commit-on-behalf-{Guid.NewGuid():N}"));
}

protected static TaskProcessRecord RecordStaleDeveloperDispatch(
    AgentOrchestratorKernel kernel,
    Goal goal,
    TaskSpec task,
    string worktree,
    string root,
    DateTimeOffset dispatchedAt,
    string suffix,
    string standardOutput = "",
    string standardError = "",
    int? childExitCode = null)
{
    var logs = Path.Combine(root, "logs");
    Directory.CreateDirectory(logs);
    var stdout = Path.Combine(logs, $"{suffix}.out.log");
    var stderr = Path.Combine(logs, $"{suffix}.err.log");
    var exit = Path.Combine(logs, $"{suffix}.exit.txt");
    var childExit = childExitCode is null ? null : Path.Combine(logs, $"{suffix}.child-exit.json");
    File.WriteAllText(stdout, standardOutput);
    File.WriteAllText(stderr, standardError);
    if (childExit is not null)
    {
        File.WriteAllText(
            childExit,
            JsonSerializer.Serialize(
                new DispatchProcessHost.DispatchChildExitRecord(888888, childExitCode!.Value, dispatchedAt.AddMinutes(1)),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }
    kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("claude-cli", $"claude prompt {suffix}", worktree, dispatchedAt));
    var process = new TaskProcessRecord(
        999999,
        $"claude prompt {suffix}",
        worktree,
        stdout,
        stderr,
        exit,
        dispatchedAt,
        null,
        null,
        ChildExitRecordPath: childExit);
    kernel.RecordTaskProcessStarted(goal.Id, task.Id, process);
    return process;
}

protected sealed class FixtureIsolatedDotnetRootScope : IDisposable
{
    private readonly string? _previousValue;
    private readonly string _root;

    public FixtureIsolatedDotnetRootScope(string root)
    {
        _root = root;
        _previousValue = Environment.GetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable);
        Environment.SetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable, _root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable, _previousValue);
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best effort; failed tests may leave files open for inspection.
        }
    }
}

}
