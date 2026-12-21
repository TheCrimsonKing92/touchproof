using System.Runtime.CompilerServices;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Form = Mcg.AgentOrchestrator.Core.PlannerBriefAmendmentAnswerForm;
using Input = Mcg.AgentOrchestrator.Core.PlannerBriefAmendmentWaitInput;
using Spec = Mcg.AgentOrchestrator.Core.PlannerBriefAmendmentWaitSpec;
using State = Mcg.AgentOrchestrator.Core.PlannerBriefAmendmentWaitState;
using Fixture = PlannerBriefAmendmentAnswerRoutingTests.Fixture;

public sealed class PlannerBriefAmendmentWaitModelTests
{
    private static readonly DateTimeOffset Since = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private const string AnswerText = "Preserve the regression coverage.";

    [Fact]
    public void OpenAndRevisionRequested_ReachEveryExit()
    {
        AssertExit(State.Open, new Input.Answer(Form.Accept), State.Accepted);
        AssertExit(State.Open, new Input.Answer(Form.Decline), State.Declined);
        AssertExit(State.Open, new Input.RevisionHoldRecorded(), State.RevisionRequested);
        AssertExit(State.Open, new Input.Superseded(), State.Superseded);
        AssertExit(State.RevisionRequested, new Input.BriefRevised(), State.Accepted);
        AssertExit(State.RevisionRequested, new Input.ReplaceDisposition(Form.Accept), State.Accepted);
        AssertExit(State.RevisionRequested, new Input.ReplaceDisposition(Form.Decline), State.Declined);
        AssertExit(State.RevisionRequested, new Input.Superseded(), State.Superseded);

        foreach (var (state, escalation) in new[]
        {
            (State.Open, "PlannerBriefAmendmentOpenStalled"),
            (State.RevisionRequested, "PlannerBriefAmendmentRevisionPendingStalled")
        })
        {
            var before = Since.AddMinutes(60).AddTicks(-1);
            AssertExit(state, new Input.CheckDeadline(Since, before), state);
            var deadline = Since.AddMinutes(60).ToOffset(TimeSpan.FromHours(-6));
            AssertExit(state, new Input.CheckDeadline(Since, deadline), State.Expired, escalation);
            AssertExit(state, new Input.CheckDeadline(Since, deadline.AddMinutes(1)), State.Expired, escalation);
            AssertBothForms(Spec.Transition(state, new Input.Answer(Form.Bare)).RejectionReason);
        }

        AssertRejected(State.Open, new Input.BriefRevised());
        AssertRejected(State.Open, new Input.ReplaceDisposition(Form.Bare));
        AssertRejected(State.Open, new Input.ReplaceDisposition(Form.Accept));
        AssertRejected(State.Open, new Input.ReplaceDisposition(Form.Decline));
        AssertRejected(State.RevisionRequested, new Input.Answer(Form.Accept));
        AssertRejected(State.RevisionRequested, new Input.Answer(Form.Decline));
        AssertRejected(State.RevisionRequested, new Input.ReplaceDisposition(Form.Bare));
        AssertRejected(State.RevisionRequested, new Input.RevisionHoldRecorded());
    }

    [Fact]
    public void TerminalStates_RejectEveryInput()
    {
        foreach (var state in new[] { State.Accepted, State.Declined, State.Superseded, State.Expired })
            foreach (var input in Inputs())
                AssertRejected(state, input);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BareAnswerToOpenAmendmentWait_IsRejectedBeforeIntentRecorded(bool agent, bool globalId)
    {
        using var fixture = new Fixture();
        var workspace = CreateRefinedWorkspace(fixture.Root);
        string[] attribution = agent ? ["--operator-actor", "author", "--actor-kind", "Agent"] : [];
        string[] target = globalId ? [fixture.Request.Id.Value] : [fixture.Goal.Id.Value[..8], fixture.Request.Id.Value[..8]];
        var exception = Assert.Throws<ArgumentException>(() =>
            Execute(fixture.Kernel, workspace, ["attention", "answer", .. target, AnswerText, .. attribution]));

        AssertBothForms(exception.Message);
        Assert.Empty(await IntentStore(workspace).ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.False(fixture.Request.IsCompleted);
    }

    [Theory]
    [InlineData(OperatorActorKind.Human)]
    [InlineData(OperatorActorKind.Agent)]
    public async Task CoordinatorRejectsBareAmendmentAnswer_ForEveryActorKind(OperatorActorKind actorKind)
    {
        using var fixture = new Fixture();
        var workspace = CreateRefinedWorkspace(fixture.Root);
        var intents = IntentStore(workspace);
        var payload = new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput,
            fixture.Request.Id.Value, fixture.Goal.Id.Value, AnswerText, actorKind);
        var intentId = Guid.NewGuid().ToString("N");
        await intents.EnqueueAsync(new OperatorIntentRecord(intentId, intentId, OperatorIntentVerbs.Answer,
            fixture.Goal.Id.Value, null, JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
            actorKind == OperatorActorKind.Human ? "operator" : "author", "cli", "local-process",
            fixture.Request.RequestedAt, ActorKind: actorKind));
        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);

        Assert.False(coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        var rejected = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        AssertBothForms(rejected.Outcome);
        Assert.False(fixture.Request.IsCompleted);
    }

    [Fact]
    public async Task BareSpecClarificationAnswer_IsApplied()
    {
        using var fixture = new Fixture();
        var workspace = CreateRefinedWorkspace(fixture.Root);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var request = fixture.Kernel.RequestHumanInput(fixture.Goal.Id, null, "What regression needs coverage?");
        Assert.Equal(HumanWaitKind.SpecClarification, request.Kind);
        Execute(fixture.Kernel, workspace, ["attention", "answer", request.Id.Value, AnswerText]);

        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        Assert.True(coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        await repository.SaveAsync(fixture.Kernel);
        coordinator.CompletePersisted([fixture.Goal.Id]);
        var applied = Assert.Single(await IntentStore(workspace).ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.True(request.IsCompleted);
        Assert.Equal(AnswerText, request.Answer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttentionShow_PrintsSpecResumeLine_InTextAndAgentReadViews(bool legacyResume)
    {
        using var fixture = new Fixture();
        var workspace = CreateRefinedWorkspace(fixture.Root);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var expected = Spec.ResumeCommand(fixture.Goal.Id, fixture.Request.Id);
        if (legacyResume)
        {
            var snapshot = fixture.Kernel.ExportSnapshot();
            fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                HumanInputRequests = [fixture.Request.ToSnapshot() with
                {
                    ResumeCommand = HumanInputRequest.BuildDefaultResumeCommand(fixture.Request.Id)
                }]
            });
            Assert.Contains("<answer>", fixture.Request.ResumeCommand);
        }
        else
        {
            Assert.Equal(expected, fixture.Request.ResumeCommand);
        }
        await repository.SaveAsync(fixture.Kernel);
        await CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory).GetAttentionQueueAsync();

        string[] args = ["attention", "show", fixture.Goal.Id.Value[..8]];
        var text = CaptureConsole(() =>
        {
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            Assert.True(CliAttentionQueryCommand.TryExecute(args, repository, workspace,
                new InMemoryModelProviderRegistry([]), ref agents, ref profiles, ref currentGoal));
        });
        var resumeLine = Assert.Single(text.ReplaceLineEndings("\n").Split('\n'),
            line => line.StartsWith("    resume: ", StringComparison.Ordinal));
        var textCommand = resumeLine["    resume: ".Length..];
        using var json = JsonDocument.Parse(CaptureConsole(() =>
            CliAttentionShowJsonQueryCommand.Execute([.. args, "--json"], repository, workspace)));
        var row = Assert.Single(json.RootElement.GetProperty("payload").GetProperty("waits").EnumerateArray());
        Assert.Equal(fixture.Request.Id.Value, row.GetProperty("id").GetString());
        foreach (var command in new[] { textCommand, row.GetProperty("resumeCommand").GetString(), row.GetProperty("nextAction").GetString() })
        {
            AssertBothForms(command);
            Assert.DoesNotContain("<answer>", command);
            Assert.Equal(expected, command);
        }
    }

    [Fact]
    public async Task OpenDeadline_RaisesOneDecisionAndClearsOnAnswer()
    {
        using var fixture = new Fixture();
        var store = CollaborationItemStore.ForDirectory(CreateRefinedWorkspace(fixture.Root).OrchestratorDirectory);
        var now = fixture.Request.RequestedAt.AddMinutes(60).AddTicks(-1);
        var attention = new PlannerBriefAmendmentHoldStalledAttention(store, () => fixture.Kernel, () => now);
        attention.ReconcileAll([fixture.Goal]);
        Assert.Empty(await store.GetAttentionQueueAsync());

        now = now.AddTicks(1);
        attention.ReconcileAll([fixture.Goal]);
        attention.ReconcileAll([fixture.Goal]);
        var item = Assert.Single(await store.GetAttentionQueueAsync());
        Assert.Equal(CollaborationItemType.Decision, item.Type);
        Assert.Equal(PlannerBriefAmendmentHoldStalledAttention.OpenPrefix + fixture.Goal.Id.Value, item.CorrelationKey);
        Assert.Contains("PlannerBriefAmendmentOpenStalled", item.Body);
        Assert.Contains(Spec.ResumeCommand(fixture.Goal.Id, fixture.Request.Id), item.Body);

        fixture.Kernel.SubmitHumanInput(fixture.Request.Id, AnswerText, amendmentDisposition: PlannerBriefAmendmentDisposition.Decline);
        attention.ReconcileAll([fixture.Goal]);
        Assert.Empty(await store.GetAttentionQueueAsync());
    }

    [Fact]
    public void StateModelDocument_MatchesSpec()
    {
        var states = Enum.GetValues<State>();
        var rows = File.ReadLines(Path.Combine(RepositoryRoot(), "docs", "state-model.md"))
            .Where(line => line.StartsWith("| ", StringComparison.Ordinal))
            .Select(line => line.Trim('|').Split('|', StringSplitOptions.TrimEntries))
            .Where(columns => states.Any(state => state.ToString() == columns[0]))
            .ToDictionary(columns => Enum.Parse<State>(columns[0]), columns => columns);

        Assert.Equal(states, rows.Keys.Order().ToArray());
        var writers = new Dictionary<State, string>
        {
            [State.Open] = "Human input registrar",
            [State.Accepted] = "Answer coordinator or brief revision orchestration",
            [State.Declined] = "Answer coordinator",
            [State.RevisionRequested] = "Answer coordinator",
            [State.Superseded] = "Human input registrar or kernel lifecycle",
            [State.Expired] = "Stalled-attention reconciliation"
        };
        Assert.Equal(TimeSpan.FromMinutes(60), Spec.OpenBound);
        Assert.Equal(TimeSpan.FromMinutes(60), Spec.RevisionRequestedBound);

        foreach (var state in states)
        {
            var row = rows[state];
            var results = Inputs().Select(input => Spec.Transition(state, input))
                .Where(result => result.RejectionReason is null).ToArray();
            var expectedExits = results.Select(result => result.Next).Where(next => next != state).Distinct().Order().ToArray();
            var documentedExits = row[4] == "None" ? [] : row[4].Split(", ").Select(Enum.Parse<State>).Order().ToArray();
            Assert.Equal(expectedExits, documentedExits);
            Assert.Equal(writers[state], row[2]);

            var forms = new[] { (Form.Accept, Spec.AcceptForm), (Form.Decline, Spec.DeclineForm) };
            var legalForms = forms.Where(form =>
            {
                Input input = state == State.RevisionRequested
                    ? new Input.ReplaceDisposition(form.Item1)
                    : new Input.Answer(form.Item1);
                return Spec.Transition(state, input).RejectionReason is null;
            }).Select(form => $"`{form.Item2}`").ToArray();
            var describedForms = legalForms.Length == 0 ? "None" : string.Join(", ", legalForms);
            if (state == State.RevisionRequested)
                describedForms += " to replace the held disposition";
            if (state == State.Expired)
                describedForms += $" for the deadline outcome. Late explicit answers follow the persisted {State.Open} or {State.RevisionRequested} state.";
            Assert.Equal(describedForms, row[1]);
            Assert.Equal(state switch
            {
                State.Open => $"{Spec.OpenBound.TotalMinutes} minutes from request creation",
                State.RevisionRequested => $"{Spec.RevisionRequestedBound.TotalMinutes} minutes from the recorded answer",
                _ => "None"
            }, row[3]);
            Assert.Equal(results.Select(result => result.Escalation).OfType<string>().SingleOrDefault() ?? "None",
                row[5]);
        }
    }

    private static IEnumerable<Input> Inputs() =>
    [
        new Input.Answer(Form.Bare),
        new Input.Answer(Form.Accept),
        new Input.Answer(Form.Decline),
        new Input.ReplaceDisposition(Form.Bare),
        new Input.ReplaceDisposition(Form.Accept),
        new Input.ReplaceDisposition(Form.Decline),
        new Input.RevisionHoldRecorded(),
        new Input.BriefRevised(),
        new Input.Superseded(),
        new Input.CheckDeadline(Since, Since.AddMinutes(60))
    ];

    private static void AssertExit(State state, Input input, State expected, string? escalation = null)
    {
        var transition = Spec.Transition(state, input);
        Assert.Equal(expected, transition.Next);
        Assert.Null(transition.RejectionReason);
        Assert.Equal(escalation, transition.Escalation);
    }

    private static void AssertRejected(State state, Input input)
    {
        var transition = Spec.Transition(state, input);
        Assert.Equal(state, transition.Next);
        Assert.Contains(state.ToString(), transition.RejectionReason);
        Assert.Null(transition.Escalation);
    }

    private static void AssertBothForms(string? text)
    {
        Assert.Contains("--amendment accept", text);
        Assert.Contains("--amendment decline", text);
    }

    private static SqliteOperatorIntentStore IntentStore(OrchestratorWorkspace workspace) =>
        SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);

    private static void Execute(AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace, string[] args)
    {
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        CaptureConsole(() => CliCommandDispatcher.ExecuteCommand(args, kernel, workspace, ref agents,
            new InMemoryModelProviderRegistry([]), ref profiles, ref currentGoal));
    }

    private static string RepositoryRoot([CallerFilePath] string sourcePath = "") =>
        VerifiedRepositoryRoot.Resolve(sourcePath, Environment.GetEnvironmentVariable);
}
