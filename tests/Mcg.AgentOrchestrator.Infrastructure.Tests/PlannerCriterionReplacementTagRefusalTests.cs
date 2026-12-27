using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class PlannerCriterionReplacementTagRefusalTests
{
    private const string Brief = """
        # Record Planner amendments

        ## Acceptance Criteria

        1. Record the decision. Developer owns; Acceptance executes. TEST-VERIFIABLE.

        ## Scope

        - `src/Existing.cs`
        """;
    private const string Untagged = "Record the decision in the authoritative brief. Tester owns; Acceptance executes.";

    [Fact]
    public void Untagged_replacement_returns_substantive_feedback()
    {
        var refusal = PlannerScopeGrantRecordCheck.Classify(Brief,
            new(1, 1, Untagged, PlannerBriefAmendmentKind.CriterionReplacement));

        Assert.NotNull(refusal);
        Assert.False(refusal.IsFormatOnly);
        Assert.Contains("criterion 1", refusal.Text, StringComparison.Ordinal);
        Assert.Contains("complete criterion ending with its owner sentence and verifiability tag", refusal.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("TEST-VERIFIABLE.")]
    [InlineData("REAL-WORLD-DEPENDENT.")]
    public void Adding_either_tag_clears_the_refusal(string tag)
    {
        var replacement = new PlannerBriefAmendmentPayload(1, 1, Untagged, PlannerBriefAmendmentKind.CriterionReplacement);
        Assert.NotNull(PlannerScopeGrantRecordCheck.Classify(Brief, replacement));
        Assert.Null(PlannerScopeGrantRecordCheck.Classify(Brief, replacement with { ProposedText = $"{Untagged} {tag}" }));
    }

    [Theory]
    [InlineData("Record the decision in the authoritative brief.")]
    [InlineData("Same as before. Tester owns; Acceptance executes.")]
    [InlineData("... Record the decision. Tester owns; Acceptance executes.")]
    [InlineData("Developer owns; Reviewer executes. Tester owns; Acceptance executes.")]
    [InlineData("Judge owns; Acceptance executes.")]
    [InlineData("Criterion 1 unchanged; Scope adds `src/New.cs`.")]
    public void Other_replacements_keep_their_existing_route(string proposal)
    {
        Assert.Null(PlannerScopeGrantRecordCheck.Classify(Brief,
            new(1, 1, proposal, PlannerBriefAmendmentKind.CriterionReplacement)));
    }

    [Fact]
    public void Scope_grants_still_check_format_and_declared_paths()
    {
        var grant = new PlannerBriefAmendmentPayload(1, 1, "Add `src/New.cs` to Scope.", PlannerBriefAmendmentKind.ScopeGrant);
        Assert.Null(PlannerScopeGrantRecordCheck.Classify(Brief, grant));
        var duplicate = PlannerScopeGrantRecordCheck.Classify(Brief, grant with { ProposedText = "Add `src/Existing.cs` to Scope." });
        Assert.NotNull(duplicate);
        Assert.False(duplicate.IsFormatOnly);
        Assert.Contains("already declared in Scope", duplicate.Text, StringComparison.Ordinal);
        var prose = PlannerScopeGrantRecordCheck.Classify(Brief, grant with { ProposedText = "Grant write scope in src/Existing.cs." });
        Assert.NotNull(prose);
        Assert.True(prose.IsFormatOnly);
        Assert.Contains("begin with the file list", prose.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Dispatch_rejects_untagged_replacement_without_opening_a_request()
    {
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan the implementation.", AgentRole.Planner);
        var goal = kernel.CreateGoal(Brief, [planner, new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Record decisions.", ["Record the decision."],
            VerificationClass.TestVerifiable, [], []));
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var now = DateTimeOffset.UtcNow;
        var dispatch = new TaskDispatchRecord("fixture", "plan", ".", now);
        kernel.RecordTaskDispatch(goal.Id, planner.Id, dispatch);
        var output = "PLANNER_BRIEF_AMENDMENT: " + JsonSerializer.Serialize(new
        {
            criterion_index = 1,
            defect = "The criterion omits the destination.",
            evidence = "src/Existing.cs:1",
            proposed_text = Untagged,
            kind = "criterion_replacement"
        });
        var batch = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);
        var verification = new TaskVerificationRecord(dispatch.Command, dispatch.WorkingDirectory, 0, output, "", now);

        Assert.True(PlannerAmendmentBatchRecorder.TryHandleDispatch(kernel, goal, planner, batch, verification, 1));
        Assert.Equal(WorkTaskStatus.Failed, planner.Status);
        Assert.Contains("has no verifiability tag", planner.LastVerification!.OrchestratorFailureReason!, StringComparison.Ordinal);
        Assert.Empty(kernel.HumanInputRequests);
        Assert.Empty(kernel.GetPendingHumanInput(goal.Id));
    }
}
