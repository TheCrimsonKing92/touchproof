using Mcg.AgentOrchestrator.Core;

public sealed class TaskBriefBoundaryMarkerBudgetTests
{
    private static readonly string[] BoundaryMarkers =
    [
        "<!-- ACCEPTANCE_FAILURE_START -->",
        "<!-- ACCEPTANCE_FAILURE_END -->",
        "<!-- ACCUMULATED_RETRY_FEEDBACK_START -->",
        "<!-- ACCUMULATED_RETRY_FEEDBACK_END -->",
        "<!-- EFFECTIVE_ACCEPTANCE_CRITERIA_CORRECTIONS_START -->",
        "<!-- EFFECTIVE_ACCEPTANCE_CRITERIA_CORRECTIONS_END -->"
    ];

    [Xunit.Fact]
    public void MarkerOnlyOverflowCollapsesNoProjectedSegmentAndKeepsMarkers()
    {
        const AgentRole role = AgentRole.Developer;
        var budget = AgentOrchestratorKernel.TaskBriefCharacterBudget(role, usesFileAccessContext: true);
        var content = new string('c', budget);
        var expected = string.Join(Environment.NewLine, BoundaryMarkers.Append(content));
        Assert.True(expected.Length > budget);

        var selection = TaskBriefBudget.Apply(
            [TaskBriefSegment.Fixed(BoundaryMarkers), TaskBriefSegment.Projected("test/content", [content], ["collapsed"])],
            role,
            usesFileAccessContext: true);

        Assert.Equal(TaskBriefBudgetDisposition.Full, Assert.Single(selection.Decisions).Disposition);
        var brief = new TaskBriefSource(GoalId.New(), TaskId.New(), role, "Test brief", selection.Segments, selection.Decisions);
        Assert.Equal(expected, brief.ProjectLegacyMarkedTextV1().Content);
    }

    [Xunit.Fact]
    public void RealContentOverflowCollapsesInPriorityOrder()
    {
        const AgentRole role = AgentRole.Developer;
        const string firstPointer = "first";
        var budget = AgentOrchestratorKernel.TaskBriefCharacterBudget(role, usesFileAccessContext: true);
        var lastContent = new string('l', 200);
        var markers = TaskBriefSegment.Fixed(BoundaryMarkers);
        var last = TaskBriefSegment.Projected("test/last", [lastContent], ["last"], collapsePriority: 20);
        var middle = TaskBriefSegment.Projected("test/middle", [new string('m', budget)], ["middle"], collapsePriority: 10);
        var first = TaskBriefSegment.Projected("test/first", [new string('f', budget)], [firstPointer], collapsePriority: 0);

        AssertCollapse([markers, last, middle, first]);

        // After the first two collapses, real content exactly fits even with a marker in the replacement.
        var middlePointerLength = budget - lastContent.Length - firstPointer.Length - 2 * Environment.NewLine.Length;
        var middleWithMarker = middle with { CollapsedLines = [new string('p', middlePointerLength), BoundaryMarkers[0]] };
        AssertCollapse([markers, last, middleWithMarker, first]);

        void AssertCollapse(IReadOnlyList<TaskBriefSegment> segments)
        {
            var selection = TaskBriefBudget.Apply(segments, role, usesFileAccessContext: true);
            Assert.Equal(
                [TaskBriefBudgetDisposition.Full, TaskBriefBudgetDisposition.Collapsed, TaskBriefBudgetDisposition.Collapsed],
                selection.Decisions.Select(decision => decision.Disposition));
            Assert.Equal(BoundaryMarkers, selection.Segments[0].Lines);
        }
    }

    [Xunit.Fact]
    public void PlannerPriorEvidenceCollapsesToSummariesPointer()
    {
        const string workingDirectory = @"C:\repo";
        const string contextDirectory = @"C:\repo\context";
        const string summariesFile = "prior-task-summaries.md";
        const string evidenceFile = "prior-task-evidence.md";
        const string researchOutput = "Research verification output.";
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var researcher = new TaskSpec(TaskId.New(), "Inspect the existing brief.", AgentRole.Researcher);
        var planner = new TaskSpec(TaskId.New(), "Plan the brief changes.", AgentRole.Planner);
        var goal = kernel.CreateGoal("Improve the brief budget.", [researcher, planner]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        kernel.RecordTaskVerification(goal.Id, researcher.Id, new TaskVerificationRecord(
            "verify research", workingDirectory, 0, researchOutput, string.Empty, clock.UtcNow));

        var budget = AgentOrchestratorKernel.TaskBriefCharacterBudget(planner.RequiredRole, usesFileAccessContext: true);
        var withinBudget = BuildBrief("goal/brief-budget", contextDirectory);
        Assert.True(withinBudget.ProjectLegacyMarkedTextV1().Content.Length <= budget);
        Assert.Contains(PriorEvidence(withinBudget).Lines, line => line.StartsWith("- Researcher:", StringComparison.Ordinal));

        var oversizedBranch = "goal/brief-budget-" + new string('b', 2 * budget);
        var overBudget = BuildBrief(oversizedBranch, contextDirectory);
        var collapsed = PriorEvidence(overBudget);
        var pointer = string.Join(Environment.NewLine, collapsed.Lines);
        Assert.Contains(summariesFile, pointer, StringComparison.Ordinal);
        Assert.DoesNotContain(evidenceFile, pointer, StringComparison.Ordinal);
        Assert.Null(collapsed.TypedProjectionIdentity);
        Assert.DoesNotContain(overBudget.BudgetDecisions, decision => decision.Identity.Value == $"context/{evidenceFile}");

        var withoutFileAccess = BuildBrief(oversizedBranch, null);
        Assert.Contains(researchOutput, PriorEvidence(withoutFileAccess).Lines);
        Assert.Null(PriorEvidence(withoutFileAccess).CollapsedLines);

        TaskBriefSource BuildBrief(string branch, string? context) => kernel.BuildTaskBriefSource(
            goal.Id, planner.Id, workingDirectory: workingDirectory, contextDirectory: context, targetBranchName: branch);

        static TaskBriefSegment PriorEvidence(TaskBriefSource brief) =>
            Assert.Single(brief.Segments, segment => segment.Lines.FirstOrDefault() == "## Prior Task Evidence");
    }
}
