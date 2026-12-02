using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class RevisedBriefPlannerWorkerContextTests : WorkerDispatchTestSupport
{
    [Xunit.Fact]
    public void DeveloperContextOmitsSupersededPlanAfterNumericBarRevision()
    {
        const string oldBar = "40 percent";
        const string sentinel = "SUPERSEDED-PLAN-4040";
        const string objective = "Summarize the source.";
        const string oldCriterion = $"The summary is at most {oldBar} of the source.";
        const string newCriterion = "The summary is at most 60 percent of the source.";
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Inspect source and plan.", AgentRole.Planner);
        var developer = new TaskSpec(TaskId.New(), "Implement the plan.", AgentRole.Developer);
        var goal = kernel.CreateGoal($"{objective}\n\n## Acceptance criteria\n\n1. {oldCriterion}", [planner, developer]);
        kernel.SetGoalRefinedSpec(goal.Id,
            new RefinedSpec(objective, [oldCriterion], VerificationClass.TestVerifiable, [], []));
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);

        var originalRoot = CreateTempDirectory();
        File.WriteAllText(Path.Combine(originalRoot, "seed.txt"), "seed");
        var stdout = Path.Combine(originalRoot, "scout.out.log");
        var stderr = Path.Combine(originalRoot, "scout.err.log");
        var exit = Path.Combine(originalRoot, "scout.exit.txt");
        File.WriteAllText(stdout, string.Join(Environment.NewLine,
            ResearcherContractFixture(),
            PlannerContractPlanFixture(),
            $"{sentinel}: enforce the limit of at most {oldBar}.",
            "WORKER_RESULT:",
            "files: none",
            "commands: source inspection",
            "tests: not-run - Scout is read-only",
            "commit: none",
            "blockers: none",
            "model_fit: fixture/model - adequate - scouting - mapped source and criteria",
            "skills: none",
            "confidence: high",
            "END_WORKER_RESULT"));
        File.WriteAllText(stderr, string.Empty);
        File.WriteAllText(exit, "0");
        var now = DateTimeOffset.UtcNow;
        kernel.RecordTaskDispatch(goal.Id, planner.Id,
            new TaskDispatchRecord("scout-worker", "scout.exe", originalRoot, now));
        kernel.RecordTaskProcessStarted(goal.Id, planner.Id,
            new TaskProcessRecord(4245, "scout.exe", originalRoot, stdout, stderr, exit, now, null, null));
        new BackgroundDispatchRunner(isStillRunning: _ => false).RefreshLatestProcess(kernel, goal.Id, planner.Id);
        Xunit.Assert.Equal(WorkTaskStatus.Completed, planner.Status);

        var writer = new WorkerArtifactWriter();
        var originalContext = writer.Write(goal, developer, originalRoot);
        var originalPlan = File.ReadAllText(Path.Combine(originalContext, "planner-plan.md"));
        Xunit.Assert.Contains(sentinel, originalPlan, StringComparison.Ordinal);
        Xunit.Assert.Contains(oldBar, originalPlan, StringComparison.Ordinal);

        var revision = kernel.ReviseGoalBrief(goal.Id, $"{objective}\n\n## Acceptance criteria\n\n1. {newCriterion}");
        Xunit.Assert.True(revision.RefinedCriteriaReDerived);

        var revisedRoot = CreateTempDirectory();
        var revisedContext = writer.Write(goal, developer, revisedRoot);
        Xunit.Assert.Contains(newCriterion, File.ReadAllText(Path.Combine(revisedContext, "objective.md")), StringComparison.Ordinal);
        foreach (var path in Directory.EnumerateFiles(revisedContext, "*", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(path);
            Xunit.Assert.DoesNotContain(sentinel, text, StringComparison.Ordinal);
            Xunit.Assert.DoesNotContain(oldBar, text, StringComparison.Ordinal);
        }
    }
}
