using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Each test owns its checkout, fake model round, and SQLite stores.
public sealed class AuthorWorkerFileRequestGrantTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Eligible_worker_request_applies_the_requested_file_to_scope(bool citeSeparateEvidence)
    {
        using var fixture = new Fixture();
        var question = citeSeparateEvidence
            ? $"May I edit `{Fixture.Source}:2` to update the input handling? See `{Fixture.Second}:2` for context."
            : null;
        var request = fixture.WorkerRequest(question);

        var prompt = await fixture.RunAuthor("scope-add: Update the input handling.");
        Assert.Contains(ConductorAuthorPrompt.WorkerFileRequestGrant, prompt, StringComparison.Ordinal);
        Assert.Contains($"{Fixture.Source}=eligible", prompt, StringComparison.Ordinal);
        var intent = Assert.Single(await fixture.Pending());
        var payload = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, Fixture.Json)!;
        Assert.Equal(request.Id.Value, payload.TargetId);
        Assert.Equal(Fixture.Source, payload.ScopeGrant?.Path);
        Assert.Null(payload.AmendmentDisposition);

        var applied = await fixture.Apply(intent);

        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.True(request.IsCompleted);
        Assert.Contains($"{Fixture.ScopePrefix}{Fixture.Source}", fixture.Goal.AuthoritativeBrief.Text, StringComparison.Ordinal);
        var decision = Assert.Single(fixture.GrantDecisions());
        Assert.Contains(new PolicyDecisionFact("requestId", request.Id.Value), decision.Facts);
        Assert.Contains(new PolicyDecisionFact("purpose", payload.ScopeGrant!.Purpose), decision.Facts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Author_prose_answer_to_clarification_with_file_citation_is_submitted(bool requestsEdit)
    {
        using var fixture = new Fixture();
        var before = fixture.Goal.AuthoritativeBrief;
        var question = requestsEdit
            ? $"May I edit `{Fixture.Source}:2` to update the input handling?"
            : $"Does the scope of the input behavior include the default from `{Fixture.Source}:2`? See `Input.Mode` at 10:45.";
        var request = fixture.WorkerRequest(question);
        const string answer = "Keep the current input default.";

        var prompt = await fixture.RunAuthor(answer, $"{Fixture.Source}:2");

        if (requestsEdit)
            Assert.Contains(ConductorAuthorPrompt.WorkerFileRequestGrant, prompt, StringComparison.Ordinal);
        else
            Assert.DoesNotContain(ConductorAuthorPrompt.WorkerFileRequestGrant, prompt, StringComparison.Ordinal);
        var intent = Assert.Single(await fixture.Pending());
        var payload = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, Fixture.Json)!;
        Assert.Equal(request.Id.Value, payload.TargetId);
        Assert.Null(payload.ScopeGrant);
        Assert.Null(payload.AdditionalScopeGrants);
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Apply(intent)).Status);
        Assert.Equal(answer, request.Answer);
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.Empty(fixture.GrantDecisions());
    }

    internal sealed class Fixture : IDisposable
    {
        internal const string Source = "src/Example/WorkerInput.cs";
        internal const string Second = "src/Example/SecondInput.cs";
        internal const string Denied = "src/Mcg.AgentOrchestrator.Core/Application/LandingPolicy.cs";
        internal const string ScopePrefix = "- `";
        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly GoalRepositoryWorktreeProvisionerFixture _repository = new();
        private readonly OrchestratorWorkspace _workspace;
        private readonly CollaborationItemStore _collaboration;
        private readonly SqliteOperatorIntentStore _intents;
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal Goal Goal { get; }
        internal string Checkout => _repository.CheckoutPath;

        internal Fixture(AgentRole role = AgentRole.Developer,
            string criterion = "Existing input behavior remains stable.")
        {
            var brief = $"""
                Update the input handling.

                ## Acceptance Criteria
                1. {criterion}

                ## Scope
                - `src/Example/EntryPoint.cs`
                """;
            _workspace = OrchestratorWorkspace.ForDirectory(_repository.Root, Checkout);
            _collaboration = CollaborationItemStore.ForDirectory(_workspace.OrchestratorDirectory);
            _intents = SqliteOperatorIntentStore.ForDirectories(_workspace.OrchestratorDirectory, _workspace.LogDirectory);
            Goal = Kernel.CreateGoal(brief.ReplaceLineEndings("\r\n"),
                [new TaskSpec(TaskId.New(), "Handle the input change.", role)]);
            Assert.Equal(Checkout, _workspace.ResolveExecutionDirectory(Goal.Id));
            Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
            CommitFiles(_repository, Source, Second, Denied);
        }

        internal static void CommitFiles(GoalRepositoryWorktreeProvisionerFixture repository, params string[] paths)
        {
            foreach (var path in paths)
            {
                var target = Path.Combine(repository.CheckoutPath, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, "// first line\n// second line\n");
            }
            repository.Git(["add", "--", .. paths]);
            repository.Git("commit", "-m", "Seed grant eligibility evidence");
        }

        internal HumanInputRequest WorkerRequest(string? question = null) =>
            Kernel.RequestHumanInputDeduplicated(Goal.Id, Goal.Tasks.Single().Id,
                question ?? $"May I grant the worker access to `{Source}:2` to update the input handling?").Request;

        internal HumanInputRequest Amendment(string proposal, string citations) =>
            Kernel.RequestHumanInputDeduplicated(Goal.Id, Goal.Tasks.Single().Id,
                $"Defect: Update the input handling.\nEvidence: {citations}",
                HumanWaitKind.PlannerBriefAmendment, amendmentCriterionIndex: 1,
                amendmentProposedText: proposal).Request;

        internal Task<string> RunAuthor(string text, params string[] evidenceReferences) =>
            RunAuthorWithResult(JsonSerializer.Serialize(new { kind = "answer", text, evidenceReferences }, Json));

        internal Task<string> RunAuthorAskOwner(string question, string recommendation) =>
            RunAuthorWithResult(JsonSerializer.Serialize(new { kind = "ask-owner", question, recommendation }, Json));

        private async Task<string> RunAuthorWithResult(string output)
        {
            var model = new Model(output);
            var host = new ConductorAuthorHost(
                new ConductorAuthorClaimStore(Path.Combine(_workspace.OrchestratorDirectory, "author-claims.db")),
                _collaboration, model, _intents, new SpecRefinerPrecedentStore(_workspace.SpecRefinerPrecedentsPath),
                _ => Checkout, new GoalLifecycleEventWriter(_workspace.GoalLifecycleEventsDirectory),
                new ConductEventLogWriter(_workspace.ConductEventsLogPath));
            try
            {
                host.ServiceTick(Kernel);
                try { await model.Rendered.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
                catch (TimeoutException ex) { throw new TimeoutException("Author model did not render the grant prompt.", ex); }
                await Task.WhenAll(host.CurrentRounds);
                host.ServiceTick(Kernel);
                return await model.Rendered.Task;
            }
            finally { host.Stop(); }
        }

        internal Task<IReadOnlyList<OperatorIntentRecord>> Pending() => _intents.ListForGoalAsync(Goal.Id.Value);

        internal async Task<OperatorIntentRecord> Enqueue(HumanInputRequest request, string text, bool author,
            OperatorScopeGrant? grant = null, PlannerBriefAmendmentDisposition? disposition = null)
        {
            var kind = author ? OperatorActorKind.Agent : OperatorActorKind.Human;
            var json = author
                ? JsonSerializer.Serialize(new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput,
                    request.Id.Value, Goal.Id.Value, text, kind, [$"{grant?.Path}:1"], AmendmentDisposition: disposition,
                    ScopeGrant: grant), Json)
                : JsonSerializer.Serialize(new
                {
                    targetKind = OperatorAnswerTargetKind.HumanInput, targetId = request.Id.Value,
                    goalId = Goal.Id.Value, text, actorKind = kind
                }, Json);
            var id = Guid.NewGuid().ToString("N");
            return await _intents.EnqueueAsync(new OperatorIntentRecord(id, id, OperatorIntentVerbs.Answer,
                Goal.Id.Value, null, json, [], author ? "author" : "operator", author ? "conductor-author" : "test",
                author ? "author" : "local", DateTimeOffset.UtcNow, ActorKind: kind));
        }

        internal async Task<OperatorIntentRecord> Apply(OperatorIntentRecord intent, bool complete = true)
        {
            var coordinator = OperatorIntentCoordinator.CreateDefault(_workspace);
            coordinator.ExecutePending(Kernel, Goal);
            if (complete)
                coordinator.CompletePersisted([Goal.Id]);
            return Assert.IsType<OperatorIntentRecord>(await _intents.GetAsync(intent.Id));
        }

        internal void RemoveCitedLine()
        {
            File.WriteAllText(Path.Combine(Checkout, Source), "// first line\n");
            _repository.Git("add", "--", Source);
            _repository.Git("commit", "-m", "Remove the cited line from the new base");
        }

        internal PolicyDecisionRecord[] GrantDecisions() => Goal.Timeline
            .Select(entry => entry.TickOutcome?.Decision)
            .OfType<PolicyDecisionRecord>()
            .Where(decision => decision.Action == "author-scope-grant").ToArray();

        public void Dispose() => _repository.Dispose();

        private sealed class Model(string output) : IConductorAuthorModelRound
        {
            internal TaskCompletionSource<string> Rendered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<string> DispatchAsync(ConductorAuthorRoundInput input, string workingDirectory,
                CancellationToken cancellationToken)
            {
                Rendered.SetResult(ConductorAuthorPrompt.Render(input));
                return Task.FromResult(output);
            }
        }
    }
}
