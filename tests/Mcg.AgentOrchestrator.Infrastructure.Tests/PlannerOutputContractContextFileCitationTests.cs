using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each validation uses an isolated worktree and a stubbed index.
public sealed class PlannerOutputContractContextFileCitationTests : WorkerDispatchTestSupport
{
    private static readonly string[] ExpectedNames =
    [
        "objective.md",
        "current-task.md",
        "research-notes.md",
        "planner-plan.md",
        "prior-task-summaries.md",
        "prior-task-evidence.md",
        "prior-goal-evidence.md",
        "deterministic-verification.md",
        "workflow-brokers.md",
        "context-budget.md",
        "selected-skills.md",
        "source-survey.md",
        "diff-summary.md",
        "subscription-preflight.md",
        "digest.md",
        "manifest.md",
        "context-package.json",
        "artifact-registry.json",
    ];

    [Xunit.Fact]
    public void AllHoldsExactlyTheWriterContextFileNames()
    {
        var names = WorkerContextFileNames.All;
        Xunit.Assert.Equal(25, names.Count);
        Xunit.Assert.True(names.SetEquals(ExpectedNames.Concat([
            LinkedBacklogRecordEvidence.FileName,
            OrchestratorWorktreeGitExclude.HandoffFileName,
            CriteriaSelfCheckPromptContext.FileName,
            WorkerStandingRules.ContextFileName,
            WorkerStandingRules.PlannerContextFileName,
            WorkerSandboxPreparer.MarkerFileName,
            WorkerSandboxPreparer.ReceiptFileName,
        ])));
        Xunit.Assert.True(names.Contains("PRIOR-GOAL-EVIDENCE.MD"));
    }

    [Xunit.Fact]
    public void WriterSourceHasNoContextFileNameLiteral()
    {
        var writer = File.ReadAllText(FindRepositoryFile(
            "src", "Mcg.AgentOrchestrator.Execution", "Workers", "WorkerArtifactWriter.cs"));
        foreach (var name in ExpectedNames)
            Xunit.Assert.DoesNotContain(name, writer, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact]
    public void AcceptsContextFileCitedInResearchPrefix()
    {
        Xunit.Assert.True(Validate(CreateTempDirectory(), "prior-goal-evidence.md", true, out var diagnostic), diagnostic);
    }

    [Xunit.Fact]
    public void AcceptsHandoffAndLinkedBacklogNamesInResearchPrefix()
    {
        var root = CreateTempDirectory();
        File.WriteAllText(Path.Combine(root, "seed.txt"), "Seed");
        var plan = "## Prior goal evidence\nInspect `linked-backlog-record.md` and `.orchestrator-handoff.md`.\n\n"
            + PlannerContractPlanFixture();
        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan(plan, root, out _, out var diagnostic,
            ["Check the paths."], readTrackedIndex: () => new GitCli.GitResult(0, string.Empty, string.Empty)), diagnostic);
    }

    [Xunit.Fact]
    public void AcceptsContextFileCitedInTargetSeams()
    {
        Xunit.Assert.True(Validate(CreateTempDirectory(), "planner-plan.md", false, out var diagnostic), diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void AcceptsMixedCaseBareContextFileName(bool inPrefix)
    {
        Xunit.Assert.True(Validate(CreateTempDirectory(), "Prior-Goal-EVIDENCE.md", inPrefix, out var diagnostic), diagnostic);
    }

    [Xunit.Fact]
    public void RejectsUnmarkedMissingNonContextPathInPrefix()
    {
        const string path = "src/Mcg.AgentOrchestrator.App/Orchestration/NotARealFile.cs";
        Xunit.Assert.False(Validate(CreateTempDirectory(), path, true, out var diagnostic));
        Xunit.Assert.Contains($"Unmarked new-file citations before the first required section: '{path}'", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void DirectoryQualifiedContextNameResolvesAgainstWorktree(bool inPrefix)
    {
        const string path = "docs/prior-goal-evidence.md";
        var root = CreateTempDirectory();
        Xunit.Assert.False(Validate(root, path, inPrefix, out var missing));
        Xunit.Assert.Contains(path, missing, StringComparison.Ordinal);

        Directory.CreateDirectory(Path.Combine(root, "docs"));
        File.WriteAllText(Path.Combine(root, path), "Evidence");
        Xunit.Assert.True(Validate(root, path, inPrefix, out var diagnostic), diagnostic);
    }

    private static bool Validate(string root, string path, bool inPrefix, out string diagnostic)
    {
        var plan = PlannerContractPlanFixture();
        if (inPrefix)
        {
            File.WriteAllText(Path.Combine(root, "seed.txt"), "Seed");
            plan = $"## Prior goal evidence\nInspect `{path}` for prior findings.\n\n" + plan;
        }
        else
        {
            plan = plan.Replace("`./seed.txt`", $"`{path}`", StringComparison.Ordinal);
        }

        return PlannerOutputContract.TryValidatePlan(plan, root, out _, out diagnostic,
            ["Check the paths."], readTrackedIndex: () => new GitCli.GitResult(0, string.Empty, string.Empty));
    }
}
