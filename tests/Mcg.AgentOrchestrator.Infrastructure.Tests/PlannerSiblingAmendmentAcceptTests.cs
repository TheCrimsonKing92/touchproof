using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using AmendmentFixture = PlannerBriefAmendmentAnswerRoutingTests.Fixture;

// Each test owns its kernel and workspace.
public sealed class PlannerSiblingAmendmentAcceptTests : CliCommandTestBase
{
    private const string OriginalFirst = "Allow the original answer to be replaced.";
    private const string OriginalSecond = "Allow the original scope to be replaced.";
    private const string OriginalThird = "Keep unrelated operator decisions.";
    private const string Ownership = "Developer owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string ProposedFirst = "Preserve the original answer when applying a sibling amendment. " + Ownership;
    private const string ProposedSecond = "Preserve the original scope when applying a sibling amendment. " + Ownership;
    private const string FirstPath = "tests/FirstSibling.cs";
    private const string SecondPath = "tests/SecondSibling.cs";
    private const string RemainingPath = "tests/RemainingSibling.cs";
    private const string GrantPurpose = "Cover sibling amendment answers";
    private const string Brief = $"""
        # Verify sibling Planner amendments

        ## Acceptance criteria

        1. {OriginalFirst}
        2. {OriginalSecond}
        3. {OriginalThird}

        ## Scope

        - `src/Existing.cs` — Existing implementation
        """;

    [Fact]
    public async Task Accepting_two_siblings_composes_both_criteria_and_scope_additions()
    {
        var (kernel, goal, planner, first, second) = RaiseSiblings(ProposedSecond);
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());

        await AcceptWithGrant(kernel, goal, first, workspace, FirstPath);
        Assert.Equal(2, goal.AuthoritativeBrief.Version);
        Assert.False(second.IsCompleted);
        await AcceptWithGrant(kernel, goal, second, workspace, SecondPath);

        Assert.Equal(3, goal.AuthoritativeBrief.Version);
        AssertComposedBrief(goal, ProposedSecond, FirstPath, SecondPath);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, first.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, second.AuthoritativeAnswer!.AmendmentDisposition);
        AssertReplannedOnce(kernel, goal, planner);
    }

    [Fact]
    public void Accepting_a_sibling_whose_target_changed_rejects_without_revising()
    {
        using var fixture = new AmendmentFixture(objective: Brief, proposedText: ProposedFirst);
        // A single Planner batch forbids duplicate indices, so register the conflicting request separately.
        var sibling = fixture.Kernel.RequestHumanInputDeduplicated(
            fixture.Goal.Id, fixture.Planner.Id, "Apply a different proposal to criterion 1.",
            HumanWaitKind.PlannerBriefAmendment, questionFingerprint: "different-criterion-one-proposal",
            amendmentCriterionIndex: 1,
            amendmentProposedText: "Retain the operator's original recorded answer. " + Ownership).Request;
        Assert.Equal(1, sibling.Amendment!.RequestedBriefVersion);
        Assert.NotEqual(fixture.Request.Id, sibling.Id);
        fixture.Kernel.SubmitHumanInput(fixture.Request.Id, "Accept the first proposal.",
            amendmentDisposition: PlannerBriefAmendmentDisposition.Accept);
        var revised = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(2, revised.Version);
        Assert.Equal(ProposedFirst, AcceptanceCriteriaParser.ParseDeclared(revised.Text)[0]);

        var error = Assert.Throws<PlannerBriefAmendmentAcceptRejectedException>(() =>
            fixture.Kernel.SubmitHumanInput(sibling.Id, "Accept the conflicting proposal.",
                amendmentDisposition: PlannerBriefAmendmentDisposition.Accept));

        Assert.Equal("The amendment targets brief v1, but the current brief is v2.", error.Message);
        Assert.Equal(revised, fixture.Goal.AuthoritativeBrief);
        Assert.False(sibling.IsCompleted);
        Assert.Empty(sibling.AnswerHistory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Declining_either_before_or_after_accept_keeps_only_the_accepted_edit(bool declineFirst)
    {
        var (kernel, goal, planner, first, second) = RaiseSiblings(ProposedSecond);

        if (declineFirst)
            DeclineSecond();
        kernel.SubmitHumanInput(first.Id, "Accept the first proposal.",
            amendmentDisposition: PlannerBriefAmendmentDisposition.Accept);
        if (!declineFirst)
            DeclineSecond();

        var revised = goal.AuthoritativeBrief;
        Assert.Equal(2, revised.Version);
        AssertComposedBrief(goal, OriginalSecond);
        Assert.DoesNotContain(ProposedSecond, revised.Text, StringComparison.Ordinal);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, first.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Equal(PlannerBriefAmendmentDisposition.Decline, second.AuthoritativeAnswer!.AmendmentDisposition);
        AssertReplannedOnce(kernel, goal, planner);

        void DeclineSecond() => kernel.SubmitHumanInput(second.Id, "Decline the second proposal.",
            amendmentDisposition: PlannerBriefAmendmentDisposition.Decline);
    }

    [Fact]
    public async Task Superseding_an_answered_sibling_preserves_the_composed_brief()
    {
        var (kernel, goal, _, first, second) =
            RaiseSiblings($"Criterion 2 is unchanged, and Scope adds `{SecondPath}` and `{RemainingPath}`.");
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());

        await AcceptWithGrant(kernel, goal, first, workspace, FirstPath);
        Assert.Equal(2, goal.AuthoritativeBrief.Version);
        PlannerScopeOnlyAmendmentAcceptTests.SeedLegacyPartialGrant(kernel, goal, second, workspace, SecondPath, GrantPurpose);
        Assert.Equal(3, goal.AuthoritativeBrief.Version);
        AssertComposedBrief(goal, OriginalSecond, FirstPath, SecondPath);
        var previous = Assert.Single(second.AnswerHistory);
        Assert.True(second.IsCompleted);

        // The next accepted scope grant supersedes the answered request and adds the remaining path.
        await AcceptWithGrant(kernel, goal, second, workspace, RemainingPath);

        Assert.Equal(4, goal.AuthoritativeBrief.Version);
        AssertComposedBrief(goal, OriginalSecond, FirstPath, SecondPath, RemainingPath);
        Assert.Equal(2, second.AnswerHistory.Count);
        var replacement = Assert.IsType<HumanInputAnswerRecord>(second.AuthoritativeAnswer);
        Assert.Equal(previous with { SupersededByAnswerId = replacement.Id }, second.AnswerHistory[0]);
        Assert.Equal(4, replacement.BriefVersion);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, replacement.AmendmentDisposition);
        Assert.Contains($"Scope additions granted: {SecondPath}, {RemainingPath}; remaining: none",
            replacement.Text, StringComparison.Ordinal);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Planner, HumanInputRequest First,
        HumanInputRequest Second) RaiseSiblings(string secondProposal)
    {
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan the implementation.", AgentRole.Planner);
        var developer = new TaskSpec(TaskId.New(), "Implement after the rulings.", AgentRole.Developer);
        var goal = kernel.CreateGoal(Brief, [planner, developer]);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(goal.Objective,
            [OriginalFirst, OriginalSecond, OriginalThird], VerificationClass.TestVerifiable, [], []));
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var output = string.Join(Environment.NewLine, AmendmentDirective(1, ProposedFirst),
            AmendmentDirective(2, secondProposal));
        const string workingDirectory = @"C:\fixture";
        var now = DateTimeOffset.UtcNow;
        kernel.RecordTaskDispatch(goal.Id, planner.Id, new TaskDispatchRecord("planner-worker", "planner.exe", workingDirectory, now));
        kernel.RecordDispatchExecutionResult(goal.Id, planner.Id,
            new TaskVerificationRecord("planner.exe", workingDirectory, 0, output, string.Empty, now, WorkerResultPresent: false));

        var requests = kernel.GetPendingBlockingHumanInput(goal.Id);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, request =>
        {
            Assert.Equal(HumanWaitKind.PlannerBriefAmendment, request.Kind);
            Assert.Equal(1, request.Amendment!.RequestedBriefVersion);
        });
        return (kernel, goal, planner, Assert.Single(requests, request => request.Amendment!.CriterionIndex == 1),
            Assert.Single(requests, request => request.Amendment!.CriterionIndex == 2));
    }

    private static string AmendmentDirective(int index, string proposal) =>
        "PLANNER_BRIEF_AMENDMENT: " + JsonSerializer.Serialize(new
        {
            criterion_index = index,
            defect = $"Criterion {index} conflicts with the regression coverage.",
            evidence = "seed.txt:1",
            proposed_text = proposal
        });

    private async Task AcceptWithGrant(AgentOrchestratorKernel kernel, Goal goal, HumanInputRequest request,
        OrchestratorWorkspace workspace, string grantedPath)
    {
        var path = Path.Combine(workspace.ExecutionDirectory, grantedPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// focused test");
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        ExecuteCliAndCapture(["attention", "answer", goal.Id.Value[..8], request.Id.Value[..8], "Apply the proposed amendment.",
            "--amendment", "accept", "--grant-file", grantedPath, "--grant-purpose", GrantPurpose], kernel, workspace);
        var pending = Assert.Single(await intents.ListForGoalAsync(goal.Id.Value),
            intent => intent.Status == OperatorIntentStatus.Pending);

        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        var result = coordinator.ExecutePending(kernel, goal);
        coordinator.CompletePersisted([goal.Id]);
        var applied = Assert.IsType<OperatorIntentRecord>(await intents.GetAsync(pending.Id));
        Assert.True(applied.Status == OperatorIntentStatus.Applied, applied.Outcome);
        Assert.True(result.MutatedGoalState);
    }

    private static void AssertComposedBrief(Goal goal, string expectedSecond, params string[] grantedPaths)
    {
        var text = goal.AuthoritativeBrief.Text;
        Assert.Equal(new[] { ProposedFirst, expectedSecond, OriginalThird }, AcceptanceCriteriaParser.ParseDeclared(text));
        var sections = text.ReplaceLineEndings("\n").Split("\n## Scope\n", StringSplitOptions.None);
        Assert.Equal(2, sections.Length);
        var scopeLines = sections[1].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[] { "- `src/Existing.cs` — Existing implementation" }
            .Concat(grantedPaths.Select(path => $"- `{path}` — {GrantPurpose}")), scopeLines);
    }

    private static void AssertReplannedOnce(AgentOrchestratorKernel kernel, Goal goal, TaskSpec planner)
    {
        Assert.Equal(WorkTaskStatus.Assigned, planner.Status);
        Assert.Null(kernel.GetPlannerBriefAmendmentRevisionPending(goal.Id));
        Assert.Single(goal.Timeline, item => item.Kind == ProgressKind.TaskRetried);
    }
}
