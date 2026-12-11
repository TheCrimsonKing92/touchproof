using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using static InfrastructureTestSupport;

// Parallel safe: each test uses private SQLite stores and async-local console capture.
public sealed class GoalRefinementCriterionlessFeasibilityTests : IDisposable
{
    private const string Criterion = "The report contains every selected record.";
    private const string ScenarioAnswer = "supply-reproducing-scenario: premise is wrong";
    private const string InvalidAnswer = "Please explain the concern.";

    private readonly string _root = CreateTempDirectory();
    private readonly AgentOrchestratorKernel _kernel = new();

    [Theory]
    [InlineData(null, ScenarioAnswer)]
    [InlineData("", "re-scope: report selected records")]
    [InlineData(" \t", "OPERATOR-OWNED")]
    public async Task ValidDisposition_ResolvesQuestionAndGateReady(string? criterion, string answer)
    {
        var scenario = await CreateTerminalAnswerAsync(answer, criterion: criterion);

        await SyncAsync(scenario);

        await AssertResolvedAsync(scenario, answer);
    }

    [Fact]
    public async Task StrandedAnswerAlreadyRecorded_ResolvesOnSync()
    {
        var scenario = await CreateTerminalAnswerAsync(ScenarioAnswer, recordedAnswer: ScenarioAnswer);
        var readiness = await EvaluateAsync(scenario);
        Assert.Equal(GoalRefinementReadiness.RepairRequired, readiness.Readiness);
        Assert.Equal("resolved-answers-pending-sync", readiness.Detail);

        await SyncAsync(scenario);
        await SyncAsync(scenario);

        await AssertResolvedAsync(scenario, ScenarioAnswer);
    }

    [Fact]
    public async Task InvalidDisposition_LeavesQuestionOpen()
    {
        var scenario = await CreateTerminalAnswerAsync(InvalidAnswer);

        await SyncAsync(scenario);

        var spec = _kernel.GetGoal(scenario.GoalId).RefinedSpec!;
        var question = Assert.Single(spec.OpenQuestions);
        Assert.Equal(scenario.Question.Id, question.Id);
        Assert.Equal("Open", question.Status);
        Assert.Equal(InvalidAnswer, question.Answer);
        Assert.Empty(spec.Decisions);
        Assert.Equal(new[] { Criterion }, spec.AcceptanceCriteria);
        Assert.Equal(GoalRefinementReadiness.AwaitingClarification, (await EvaluateAsync(scenario)).Readiness);
    }

    [Fact]
    public async Task InvalidDisposition_ReraisesOpenItemListedByAttentionShow()
    {
        var scenario = await CreateTerminalAnswerAsync(InvalidAnswer, recordedAnswer: InvalidAnswer);
        Assert.Equal(GoalRefinementReadiness.RepairRequired, (await EvaluateAsync(scenario)).Readiness);

        await SyncAsync(scenario);

        var items = await scenario.Collaboration.ListAsync(scenario.GoalId.Value);
        var reopened = Assert.Single(items, item => !CollaborationItemLifecycle.IsTerminal(item.Status));
        Assert.Equal(CollaborationItemType.Clarification, reopened.Type);
        Assert.Equal(scenario.Question.Id, reopened.CorrelationKey);
        Assert.Contains("Fork kind: feasibility", reopened.Body);
        Assert.Contains("re-scope:", reopened.Body);
        Assert.Contains("OPERATOR-OWNED", reopened.Body);
        Assert.Contains("supply-reproducing-scenario:", reopened.Body);

        await SyncAsync(scenario);

        var afterReplay = await scenario.Collaboration.ListAsync(scenario.GoalId.Value);
        Assert.Equal(reopened.Id,
            Assert.Single(afterReplay, item => !CollaborationItemLifecycle.IsTerminal(item.Status)).Id);

        var repository = CreateMigratedStateRepository(scenario.Workspace.SqliteStatePath);
        await repository.SaveAsync(_kernel);
        var queries = SqliteOrchestratorStateRepository.OpenReadOnly(scenario.Workspace.SqliteStatePath);
        var output = AsyncLocalConsoleRouter.Capture(() => CliAttentionShowJsonQueryCommand.Execute(
            ["attention", "show", scenario.GoalId.Value[..8], "--json"], queries, scenario.Workspace));
        using var document = JsonDocument.Parse(output);
        var payload = document.RootElement.GetProperty("payload");
        Assert.Equal(scenario.GoalId.Value, payload.GetProperty("goalId").GetString());
        var row = Assert.Single(payload.GetProperty("items").EnumerateArray());
        Assert.Equal(reopened.Id, row.GetProperty("id").GetString());
        Assert.Equal(scenario.Question.Id, row.GetProperty("correlationKey").GetString());
    }

    [Fact]
    public void AwaitingClarificationReason_NoOpenItem_NamesEveryOpenQuestionId()
    {
        var goal = _kernel.CreateGoal("Build the selected records report.");
        var first = QuestionId(goal.Id, "a-first");
        var second = QuestionId(goal.Id, "z-second");
        var answered = QuestionId(goal.Id, "answered");
        _kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Report selected records.", [Criterion],
            VerificationClass.TestVerifiable, [],
            [new(second, "Which records?", "observable-behavior", "Open"),
             new(answered, "Which layout?", "observable-behavior", "Answered", Answer: "Table"),
             new(first, "Which columns?", "observable-behavior", "open")]));

        var result = GoalRefinementGate.Evaluate(_kernel.GetGoal(goal.Id), null, new([]));

        Assert.Equal(GoalRefinementReadiness.AwaitingClarification, result.Readiness);
        Assert.Contains($"{first}, {second}", result.Detail);
        Assert.DoesNotContain(answered, result.Detail);
        Assert.Contains($"revise {goal.Id.Value[..8]} --brief-file <path> --reason-file <path>", result.Detail);
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);

    private async Task<Scenario> CreateTerminalAnswerAsync(
        string answer, string? criterion = null, string? recordedAnswer = null)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var goal = _kernel.CreateGoal($"Build the selected records report.\n\n## Acceptance criteria\n\n1. {Criterion}");
        var question = new RefinedSpecOpenQuestion(QuestionId(goal.Id, "report-premise"),
            "Is the report premise correct?", AcceptanceCriterionFeasibility.ForkKind, "Open",
            Answer: recordedAnswer, TopicKey: "report-premise", Criterion: criterion);
        _kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Report selected records.", [Criterion],
            VerificationClass.TestVerifiable, [], [question]));

        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        await collaboration.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
            "Report premise", $"Question: {question.Question}\nFork kind: feasibility", question.Id);
        Assert.True(await collaboration.TryResolveAsync(question.Id, answer));
        var terminal = Assert.Single(await collaboration.ListAsync(goal.Id.Value));
        Assert.True(CollaborationItemLifecycle.IsTerminal(terminal.Status));
        Assert.Equal(answer, terminal.Resolution);

        var service = new GoalRefinementService(
            new InMemoryModelProviderRegistry([]), ModelFunctionCatalogStore.Load(workspace.ModelFunctionCatalogPath),
            collaboration, new SpecRefinerPrecedentStore(workspace.SpecRefinerPrecedentsPath),
            WorkerProfileCatalog.Default(), rawOutputDirectory: workspace.LogDirectory);
        return new(workspace, goal.Id, question, collaboration, service);
    }

    private async Task SyncAsync(Scenario scenario)
    {
        await scenario.Service.SyncAnsweredFeasibilityClarificationsAsync(_kernel, scenario.GoalId);
        await scenario.Service.SyncAnsweredClarificationsAsync(_kernel, scenario.GoalId);
    }

    private async Task<GoalRefinementReadinessResult> EvaluateAsync(Scenario scenario) =>
        GoalRefinementGate.Evaluate(_kernel.GetGoal(scenario.GoalId), null,
            new(await scenario.Collaboration.ListAsync(scenario.GoalId.Value)));

    private async Task AssertResolvedAsync(Scenario scenario, string answer)
    {
        var spec = _kernel.GetGoal(scenario.GoalId).RefinedSpec!;
        var question = Assert.Single(spec.OpenQuestions);
        Assert.Equal(scenario.Question with { Status = "Answered", Answer = answer }, question);
        Assert.Equal(new RefinedSpecDecision(question.Question, answer, $"Answered by operator (key: {question.Id})"),
            Assert.Single(spec.Decisions));
        Assert.Equal(new[] { Criterion }, spec.AcceptanceCriteria);
        Assert.Empty(spec.OperatorOwnedAcceptanceCriteria);
        Assert.Equal(GoalRefinementReadiness.Ready, (await EvaluateAsync(scenario)).Readiness);
    }

    private static string QuestionId(GoalId goalId, string topic) =>
        $"{GoalRefinementService.CorrelationKeyPrefix}{goalId.Value}:{topic}";

    private sealed record Scenario(
        OrchestratorWorkspace Workspace,
        GoalId GoalId,
        RefinedSpecOpenQuestion Question,
        CollaborationItemStore Collaboration,
        GoalRefinementService Service);
}
