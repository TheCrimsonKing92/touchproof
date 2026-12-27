using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

internal sealed class PreTesterDeferredEvidenceExitScenario : IDisposable
{
    internal const string CandidateSha = "bbb2222";
    internal const string BaseSha = "aaa1111";
    internal const string Prefix = "pre-tester-deferred-evidence skipped: ";

    internal const string EmptySelectionReason =
        " reason=The diff changed no test class, and no resolvable test classes were declared.";
    public string Root { get; } = ConductorDriverFixture.CreateTempDirectory();
    public AgentOrchestratorKernel Kernel { get; }
    public Goal Goal { get; }
    public TaskSpec Developer { get; }
    public TaskSpec Tester { get; }

    public string Worktree => GoalWorktrees.WorktreePath(Root, Goal.Id);
    public string Candidate { get; }
    public string Baseline { get; }

    public PreTesterDeferredEvidenceExitScenario(string? testsField, string? projectName = null, string? className = null,
        Func<string, (string Baseline, string Candidate)>? prepareCandidate = null)
    {
        (Kernel, Goal) = SoftwareGoal("Pre-Tester deferred evidence exit notes");
        Developer = Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        Tester = Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
        foreach (var task in Goal.Tasks.TakeWhile(task => task.Id != Developer.Id))
            PassVerification(Kernel, Goal, task);
        Directory.CreateDirectory(Worktree);
        (Baseline, Candidate) = prepareCandidate?.Invoke(Worktree) ?? (BaseSha, CandidateSha);
        DispatchTask(Kernel, Goal, Developer, baseCommit: Baseline);
        var lines = new List<string> { "WORKER_RESULT:", "files: tests/DeferredAlphaTests.cs", "commands: none" };
        if (testsField is not null) lines.Add("tests: " + testsField);
        lines.AddRange(["commit: none", "blockers: none", "assigned_scope_complete: true",
            "model_fit: test/model - adequate - fixture", "skills: none", "confidence: high", "END_WORKER_RESULT"]);
        var output = string.Join(Environment.NewLine, lines);
        Kernel.RecordTaskVerification(Goal.Id, Developer.Id, new TaskVerificationRecord(
            "test.exe", "C:\\tmp", 0, output, "", DateTimeOffset.UtcNow,
            WorkerResultPresent: true, HasCommittedChanges: true));
        var worktree = Worktree;
        if (prepareCandidate is null)
            File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: fixture");
        if (projectName is null || className is null) return;
        var project = Path.Combine(worktree, "tests", projectName);
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, projectName + ".csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(project, className + ".cs"),
            "public class " + className + " { [Xunit.Fact] public void Runs() {} }");
    }

    public IReadOnlyList<string> ExitNotes() => Goal.Timeline
        .Where(evt => evt.TaskId == Developer.Id && evt.Kind == ProgressKind.TaskNote &&
                      evt.Message.StartsWith(Prefix, StringComparison.Ordinal))
        .Select(evt => evt.Message).ToArray();

    public void AssertSkipped(string expected, Func<string, string, string, IReadOnlyList<FindingEvidenceSelection>>? readDiff = null)
    {
        var runs = 0;
        var roles = new List<AgentRole>();
        var driver = Driver(_ =>
        {
            runs++;
            throw new Xunit.Sdk.XunitException("Skipped pre-Tester evidence must not run.");
        }, roles.Add);

        driver.PreTesterDiffSelection = readDiff;
        driver.AdvanceOnce(Goal, ConductorAutonomyPolicy.Conservative);

        Assert.Equal(Prefix + expected, Assert.Single(ExitNotes()));
        Assert.Equal(0, runs);
        Assert.Equal([AgentRole.Tester], roles);
    }

    public ConductorDriver Driver(Func<string, FocusedEvidenceRunResult> run,
        Action<AgentRole> dispatched,
        Mcg.AgentOrchestrator.Infrastructure.AcceptanceGateEngineSettings? settings = null)
    {
        var driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getPreReviewEvidenceContext: _ => NoPreReviewContext(Candidate),
            getFindingEvidenceEngineSettings: _ => settings ?? new(),
            focusedEvidenceAttemptCoordinator: new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(Root, "attempts"), Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, runInline: true,
                acquireStableSlotLease: (_, _) => null),
            runFocusedEvidence: (_, request) => run(request),
            dispatchAndStart: goal =>
            {
                dispatched(goal.Tasks.First(task => task.Status == WorkTaskStatus.Assigned).RequiredRole);
                return DispatchStartOutcome.Started();
            },
            recordTaskNote: (goalId, taskId, message) =>
                Kernel.RecordTaskNote(goalId, taskId, message),
            recordFindingEvidenceRequest: (goalId, taskId, message) =>
                Kernel.RecordFindingEvidenceRequest(goalId, taskId, message),
            recordFindingEvidenceRun: (goalId, taskId, message) =>
                Kernel.RecordFindingEvidenceRun(goalId, taskId, message),
            executionDirectory: Root);
        driver.OverrideDeveloperCompletionStructuralPreflightForTests(
            _ => new DeveloperCompletionStructuralFindings(false, "clean"),
            TimeSpan.FromSeconds(5));
        return driver;
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(Root);
}
