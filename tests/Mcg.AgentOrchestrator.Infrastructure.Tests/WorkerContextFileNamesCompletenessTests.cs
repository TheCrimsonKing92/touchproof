using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each dispatch has a private worktree and backlog.
public sealed class WorkerContextFileNamesCompletenessTests : WorkerDispatchTestSupport
{
    [Fact]
    public async Task PlannerDispatchCreatesOnlyListedContextFiles()
    {
        var (worktree, context) = await PreparePlannerDispatch();
        Assert.True(File.Exists(Path.Combine(worktree, OrchestratorWorktreeGitExclude.HandoffFileName)));
        Assert.True(File.Exists(Path.Combine(context, LinkedBacklogRecordEvidence.FileName)));
        Assert.Empty(UnlistedFiles(worktree, context));
    }

    [Fact]
    public async Task CompletenessCheckDetectsUnlistedOrchestratorFile()
    {
        var (worktree, context) = await PreparePlannerDispatch();
        const string unknown = ".orchestrator-future-context.md";
        var nested = Directory.CreateDirectory(Path.Combine(context, "future"));
        File.WriteAllText(Path.Combine(nested.FullName, unknown), "Future context");
        Assert.Equal(unknown, Assert.Single(UnlistedFiles(worktree, context)));
    }

    private static IEnumerable<string> UnlistedFiles(string worktree, string context) =>
        Directory.EnumerateFiles(context, "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(worktree))
            .Select(path => Path.GetFileName(path))
            .Where(name => !WorkerContextFileNames.All.Contains(name));

    private static async Task<(string Worktree, string Context)> PreparePlannerDispatch()
    {
        var root = CreateTempDirectory();
        var worktree = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
        var storePath = Path.Combine(root, "backlog.db");
        var item = await new BacklogStore(storePath).AddAsync("Linked item", "Improve the login flow.");
        var kernel = new AgentOrchestratorKernel();
        var prior = new TaskSpec(TaskId.New(), "Inspect the login flow.", AgentRole.Developer);
        var planner = new TaskSpec(TaskId.New(), "Plan the login changes.", AgentRole.Planner);
        var goal = kernel.CreateGoal("Improve the login flow.", [prior, planner]);
        kernel.SetGoalSourceBacklogItemId(goal.Id, item.Id);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        kernel.ReportTaskProgress(goal.Id, prior.Id, WorkTaskStatus.Completed, "Done.");
        kernel.RecordTaskVerification(goal.Id, prior.Id, new TaskVerificationRecord(
            "inspect", worktree, 0, "Login inspected.", string.Empty, DateTimeOffset.UtcNow));

        WorkerProfileDispatcher.PrepareTask(kernel, goal, planner,
            new WorkerProfile("codex-cli", "codex exec --sandbox {sandboxMode} --cd {workingDirectory}"),
            Path.Combine(root, "prompts"), worktree, DateTimeOffset.UtcNow,
            orchestratorSkillDirectory: Path.Combine(root, "skills"),
            backlogStorePath: storePath, repositoryFacts: WorkerTargetRepositoryFacts.Unavailable);
        return (worktree, Path.Combine(worktree, ".orchestrator-context", goal.Id.Value));
    }
}
