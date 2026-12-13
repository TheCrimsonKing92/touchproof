using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class CliCommandTestsAttentionAnswerIntent : CliCommandTestBase
{
    private protected override bool UsesGit => false;

    [Xunit.Fact]
    public async Task Feasibility_answer_without_disposition_is_refused_before_enqueue()
    {
        var (workspace, kernel, goal, item) = await CreateClarificationAsync("feasibility");

        var error = Xunit.Assert.Throws<ArgumentException>(() => ExecuteCliAndCapture(
            ["attention", "answer", item.Id[..8], "Measure both conductor gates."], kernel, workspace));

        foreach (var form in FeasibilityAnswerForm.Forms)
            Xunit.Assert.Contains(form.Display, error.Message, StringComparison.Ordinal);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        Xunit.Assert.Empty(await intents.ListForGoalAsync(goal.Id.Value));
    }

    [Xunit.Theory]
    [Xunit.InlineData("OPERATOR-OWNED", null)]
    [Xunit.InlineData("re-scope: Assert the pure mapper output", null)]
    [Xunit.InlineData("supply-reproducing-scenario: fixture scenario A", null)]
    [Xunit.InlineData("Measure both conductor gates.", "developer")]
    public async Task Feasibility_answer_with_accepted_form_is_enqueued(string answer, string? route)
    {
        await AssertClarificationAnswerEnqueuedAsync("feasibility", answer, route);
    }

    [Xunit.Fact]
    public async Task Non_feasibility_answer_with_arbitrary_text_is_enqueued()
    {
        await AssertClarificationAnswerEnqueuedAsync("scope", "Use the selected scope.", route: null);
    }

    [Xunit.Fact]
    public async Task Attention_listings_show_answer_form_only_for_feasibility_items()
    {
        var (workspace, kernel, goal, feasibility) = await CreateClarificationAsync("feasibility");
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(kernel);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var ordinary = await store.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
            "Scope", "Question: Which scope?\nFork kind: scope", $"spec-clarification:{goal.Id.Value}:scope-form");

        var lines = ExecuteCliAndCapture(["attention", "show"], kernel, workspace).ReplaceLineEndings("\n").Split('\n');
        var feasibilityLine = Array.FindIndex(lines, line => line.Contains($"item={feasibility.Id} ", StringComparison.Ordinal));
        var ordinaryLine = Array.FindIndex(lines, line => line.Contains($"item={ordinary.Id} ", StringComparison.Ordinal));
        Xunit.Assert.True(feasibilityLine >= 0);
        Xunit.Assert.True(ordinaryLine >= 0);
        var formLine = Xunit.Assert.Single(lines, line => line.StartsWith("    answer form: ", StringComparison.Ordinal));
        Xunit.Assert.Equal(lines[feasibilityLine + 1], formLine);
        foreach (var form in FeasibilityAnswerForm.Forms)
            Xunit.Assert.Contains(form.Display, formLine, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("answer form:", lines[ordinaryLine + 1], StringComparison.Ordinal);

        using var json = JsonDocument.Parse(AttentionShowAgentReadView.Render(null, [], [feasibility, ordinary], _ => null));
        var rows = json.RootElement.GetProperty("payload").GetProperty("items").EnumerateArray().ToArray();
        var feasibilityRow = Xunit.Assert.Single(rows, row => row.GetProperty("id").GetString() == feasibility.Id);
        var ordinaryRow = Xunit.Assert.Single(rows, row => row.GetProperty("id").GetString() == ordinary.Id);
        foreach (var form in FeasibilityAnswerForm.Forms)
            Xunit.Assert.Contains(form.Display, feasibilityRow.GetProperty("answerForm").GetString(), StringComparison.Ordinal);
        Xunit.Assert.False(ordinaryRow.TryGetProperty("answerForm", out _));
    }

    private async Task AssertClarificationAnswerEnqueuedAsync(string forkKind, string answer, string? route)
    {
        var (workspace, kernel, goal, item) = await CreateClarificationAsync(forkKind);
        string[] flags = route is null ? [] : ["--route", route];
        ExecuteCliAndCapture(["attention", "answer", goal.Id.Value[..8], item.Id[..8], answer, ..flags], kernel, workspace);

        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var intent = Xunit.Assert.Single(await intents.ListForGoalAsync(goal.Id.Value));
        Xunit.Assert.Equal(OperatorIntentVerbs.Answer, intent.Verb);
        Xunit.Assert.Equal(OperatorIntentStatus.Pending, intent.Status);
        var payload = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options);
        Xunit.Assert.NotNull(payload);
        Xunit.Assert.Equal(OperatorAnswerTargetKind.Clarification, payload.TargetKind);
        Xunit.Assert.Equal(item.Id, payload.TargetId);
        Xunit.Assert.Equal(answer, payload.Text);
        Xunit.Assert.Equal(route, payload.RouteRole);
    }

    private async Task<(OrchestratorWorkspace Workspace, AgentOrchestratorKernel Kernel, Goal Goal, CollaborationItem Item)>
        CreateClarificationAsync(string forkKind)
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Answer a clarification");
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var item = await store.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
            "Choose an answer", $"Fork kind: {forkKind}", $"spec-clarification:{goal.Id.Value}:answer-form");
        return (workspace, kernel, goal, item);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task Amendment_decline_flag_routes_initial_and_late_answers(bool late)
    {
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner);
        var goal = kernel.CreateGoal("Decline a Planner amendment through attention", [planner]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var request = kernel.RequestHumanInputDeduplicated(goal.Id, planner.Id, "Request a criterion amendment",
            kind: HumanWaitKind.PlannerBriefAmendment, amendmentCriterionIndex: 1).Request;
        if (late) kernel.SubmitHumanInput(request.Id, "Accept the proposed text.");
        const string answer = "Keep the current criterion.\nUse the current brief.";

        ExecuteCliAndCapture(["attention", "answer", goal.Id.Value[..8], request.Id.Value[..8], answer,
            "--amendment", "decline"], kernel, workspace);

        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var pending = Xunit.Assert.Single(await intents.ListForGoalAsync(goal.Id.Value));
        var payload = System.Text.Json.JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(pending.PayloadJson, OperatorIntentJson.Options);
        Xunit.Assert.Equal(PlannerBriefAmendmentDisposition.Decline, payload!.AmendmentDisposition);
        Xunit.Assert.Equal(answer, payload.Text);
        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        Xunit.Assert.True(coordinator.ExecutePending(kernel, goal).MutatedGoalState);
        coordinator.CompletePersisted([goal.Id]);
        Xunit.Assert.Equal(OperatorIntentStatus.Applied, (await intents.GetAsync(pending.Id))!.Status);
        Xunit.Assert.Equal(WorkTaskStatus.Assigned, planner.Status);
        Xunit.Assert.Equal(1, goal.AuthoritativeBrief.Version);
        Xunit.Assert.Null(kernel.GetPlannerBriefAmendmentRevisionPending(goal.Id));
        Xunit.Assert.Contains(answer, Xunit.Assert.Single(goal.Timeline.Where(item => item.Kind == ProgressKind.TaskRetried)).Message);
        Xunit.Assert.Equal(late ? 2 : 1, request.AnswerHistory.Count);
    }

    [Xunit.Fact]
    public async Task Amendment_flag_without_payload_is_rejected_before_enqueue()
    {
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Ordinary clarification is not an amendment");
        var request = kernel.RequestHumanInput(goal.Id, null, "Ordinary clarification");

        var error = Xunit.Assert.Throws<ArgumentException>(() => ExecuteCliAndCapture(
            ["attention", "answer", request.Id.Value[..8], "Decline", "--amendment", "decline"], kernel, workspace));

        Xunit.Assert.Contains("requires a request carrying a Planner brief amendment payload", error.Message);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        Xunit.Assert.Empty(await intents.ListForGoalAsync(goal.Id.Value));
        Xunit.Assert.False(request.IsCompleted);
    }

    [Xunit.Fact]
    public async Task Attention_answer_queues_until_tick_then_rejects_answered_item()
    {
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Answer by intent");
        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var item = await collaboration.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
            "Scope", "Which scope?", $"spec-clarification:{goal.Id.Value}:scope:answer-intent")
            .WaitAsync(TimeSpan.FromSeconds(30));

        var output = ExecuteCliAndCapture(
            ["attention", "answer", goal.Id.Value[..8], item.Id[..8], "Use selected scope"],
            kernel, workspace);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var pending = Xunit.Assert.Single(await intents.ListForGoalAsync(goal.Id.Value).WaitAsync(TimeSpan.FromSeconds(30)));
        Xunit.Assert.Contains($"id={pending.Id} verb=answer", output);
        Xunit.Assert.Contains("status=Pending", output);
        Xunit.Assert.Equal(OperatorIntentStatus.Pending, pending.Status);
        Xunit.Assert.Equal(OperatorActorKind.Human, pending.ActorKind);
        Xunit.Assert.Equal(CollaborationItemStatus.Raised,
            (await collaboration.ListAsync(goal.Id.Value).WaitAsync(TimeSpan.FromSeconds(30))).Single().Status);

        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        Xunit.Assert.True(coordinator.ExecutePending(kernel, goal).MutatedGoalState);
        coordinator.CompletePersisted([goal.Id]);
        Xunit.Assert.Equal(OperatorIntentStatus.Applied,
            (await intents.GetAsync(pending.Id).WaitAsync(TimeSpan.FromSeconds(30)))!.Status);

        var duplicateOutput = ExecuteCliAndCapture(
            ["attention", "answer", "--actor-kind", "Agent", "--operator-actor", "author-agent",
                goal.Id.Value[..8], item.Id[..8], "Another scope"],
            kernel, workspace);
        Xunit.Assert.Contains("status=Pending", duplicateOutput);
        var duplicate = (await intents.ListForGoalAsync(goal.Id.Value).WaitAsync(TimeSpan.FromSeconds(30)))
            .Single(intent => intent.Id != pending.Id);
        Xunit.Assert.Equal(OperatorActorKind.Agent, duplicate.ActorKind);
        coordinator.ExecutePending(kernel, goal);
        var rejected = await intents.GetAsync(duplicate.Id).WaitAsync(TimeSpan.FromSeconds(30));
        Xunit.Assert.Equal(OperatorIntentStatus.Rejected, rejected!.Status);
        Xunit.Assert.Contains("already answered", rejected.Outcome);
        Xunit.Assert.Null(await collaboration.GetDecisionStateAsync($"answer-{duplicate.Id}")
            .WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
