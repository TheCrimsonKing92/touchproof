using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each scenario owns its collaboration database, ruling file and logs.
public sealed class StandingRulingRefinementTests
{
    private const string ForkKind = "security";
    private const string TopicKey = "file-identity-cache";
    private const string Question = "What should key the in-process cache?";
    private const string Decision = "Use the file identity. Keep the normalized path for display only.";
    private const string Objective = "Implement the in-process file cache.";
    private static readonly DateTimeOffset RecordedAt = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CoveredAskFork_AppliesFullRulingWithoutClarification()
    {
        using var scenario = new Scenario();
        var ruling = CreateRuling("ruling-file-cache");
        await scenario.RecordAsync(ruling);

        var result = await scenario.RefineAsync();

        Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        Assert.Empty(result.Spec.OpenQuestions);
        Assert.Empty(await scenario.Store.ListAsync(scenario.GoalId.Value));
        var decision = Assert.Single(result.Spec.Decisions);
        Assert.Equal(Question, decision.Question);
        Assert.Equal(Decision, decision.Choice);
        Assert.Contains(ruling.Id, decision.Rationale, StringComparison.Ordinal);
        Assert.Contains(ruling.Scope.Description, decision.Rationale, StringComparison.Ordinal);
        Assert.Contains(ruling.SourceGoalId, decision.Rationale, StringComparison.Ordinal);
        Assert.Single(scenario.PolicyMessages(), message => message.Contains(ruling.Id, StringComparison.Ordinal));

        var applied = Assert.Single(await scenario.Activity.ListAllAsync());
        Assert.Equal(StandingRulingActivityKind.Applied, applied.Kind);
        Assert.Equal(scenario.GoalId.Value, applied.GoalId);
        Assert.Equal(ruling.Id, applied.RulingId);
        Assert.Null(applied.CorrelationKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UncoveredAskFork_RaisesClarificationAsBefore(bool retireRuling)
    {
        using var scenario = new Scenario();
        var ruling = CreateRuling("uncovered-ruling");
        if (!retireRuling)
            ruling = ruling with { Scope = ruling.Scope with { TopicKeys = ["other-cache"] } };
        await scenario.RecordAsync(ruling);
        if (retireRuling)
        {
            var retirement = await scenario.Rulings.RetireAsync(ruling.Id, "Scope was withdrawn.");
            Assert.True(retirement.Succeeded, retirement.Failure);
        }

        var actual = await AssertClarificationAsync(scenario, await scenario.RefineAsync());

        Assert.Equal(TopicKey, actual.Subject);
        var expectedBody = $"""
            Question: {Question}
            Fork kind: {ForkKind}
            Topic key: {TopicKey}
            Blast radius: high
            Refiner confidence: low

            Please provide your answer to resolve this ambiguity before the goal can proceed.

            Goal objective: {Objective}
            """;
        Assert.Equal(expectedBody.ReplaceLineEndings("\n"), actual.Body.ReplaceLineEndings("\n"));
        Assert.Equal($"spec-clarification:{scenario.GoalId.Value}:{TopicKey}", actual.CorrelationKey);
        Assert.DoesNotContain(scenario.PolicyMessages(),
            message => message.Contains("standing ruling", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task IdenticalCoveringDecisions_UseEarliestTimeThenOrdinalId()
    {
        using var scenario = new Scenario();
        var earliest = CreateRuling("b-earliest");
        var tieWinner = CreateRuling("A-earliest") with { Decision = $"  {Decision}  " };
        await scenario.RecordAsync(CreateRuling("0-later") with { RecordedAt = RecordedAt.AddDays(1) });
        await scenario.RecordAsync(earliest);
        await scenario.RecordAsync(tieWinner);

        var result = await scenario.RefineAsync();

        Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        Assert.Empty(await scenario.Store.ListAsync(scenario.GoalId.Value));
        var decision = Assert.Single(result.Spec.Decisions);
        Assert.Equal(tieWinner.Decision, decision.Choice);
        Assert.Contains(tieWinner.Id, decision.Rationale, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConflictingCoveringRulings_RaiseClarificationAndRecordBothIds()
    {
        using var scenario = new Scenario();
        var first = CreateRuling("ruling-file-identity");
        var second = CreateRuling("ruling-normalized-path") with { Decision = "Use the normalized path as the key." };
        await scenario.RecordAsync(first);
        await scenario.RecordAsync(second);

        await AssertClarificationAsync(scenario, await scenario.RefineAsync());

        var conflict = Assert.Single(scenario.PolicyMessages(),
            message => message.Contains("conflicting standing rulings", StringComparison.Ordinal));
        Assert.Contains(first.Id, conflict, StringComparison.Ordinal);
        Assert.Contains(second.Id, conflict, StringComparison.Ordinal);
    }

    private static StandingRuling CreateRuling(string id) => new(
        id, TopicKey, Decision, new([ForkKind], [TopicKey], "In-process caches keyed on file identity"),
        "answer-file-cache", "goal-file-cache", "cache-owner", RecordedAt);

    private static async Task<CollaborationItem> AssertClarificationAsync(Scenario scenario, RefinementResult result)
    {
        Assert.Equal(RefinementOutcome.AwaitingClarification, result.Outcome);
        Assert.Empty(result.Spec.Decisions);
        Assert.Equal(Question, Assert.Single(result.Spec.OpenQuestions).Question);
        var item = Assert.Single(await scenario.Store.ListAsync(scenario.GoalId.Value));
        Assert.Equal(CollaborationItemType.Clarification, item.Type);
        Assert.Equal(CollaborationItemStatus.Raised, item.Status);
        return item;
    }

    private sealed class Scenario : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("standing-ruling-refinement-").FullName;
        private readonly AgentOrchestratorKernel _kernel = new();

        public Scenario()
        {
            GoalId = _kernel.CreateGoal(Objective).Id;
            Store = new CollaborationItemStore(Path.Combine(_root, "collaboration-items.db"));
            Rulings = new StandingRulingStore(Path.Combine(_root, "standing-rulings.json"));
            Activity = new StandingRulingActivityLog(OrchestratorWorkspace.ForDirectory(_root).StandingRulingActivityPath);
        }

        public GoalId GoalId { get; }
        public CollaborationItemStore Store { get; }
        public StandingRulingStore Rulings { get; }
        public StandingRulingActivityLog Activity { get; }

        public async Task RecordAsync(StandingRuling ruling)
        {
            var result = await Rulings.RecordAsync(ruling);
            Assert.True(result.Succeeded, result.Failure);
        }

        public IEnumerable<string> PolicyMessages() => _kernel.GetGoal(GoalId).Timeline
            .Where(entry => entry.Kind == ProgressKind.GoalPolicyDecision)
            .Select(entry => entry.Message);

        public async Task<RefinementResult> RefineAsync()
        {
            var json = JsonSerializer.Serialize(new
            {
                behavioralContract = "Cache the file result.",
                acceptanceCriteria = new[] { "Returns the cached file result." },
                verificationClass = "TestVerifiable",
                decisions = Array.Empty<object>(),
                forks = new[] { new
                {
                    kind = ForkKind, topicKey = TopicKey, refinerConfidence = "low", blastRadius = "high",
                    question = Question, choice = "", rationale = "Operator decision needed."
                } }
            });
            var provider = new FakeSmokeProvider(text: $"```json\n{json}\n```", providerName: "fake-refiner");
            var catalog = new ModelFunctionCatalog([
                new ModelFunctionBinding(ModelFunctionPurposes.SpecRefiner, ModelLane.CheapApi,
                    new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
            ]);
            var service = new GoalRefinementService(new InMemoryModelProviderRegistry([provider]),
                catalog, Store, new SpecRefinerPrecedentStore(Path.Combine(_root, "precedents.json")),
                rawOutputDirectory: Path.Combine(_root, "logs"), standingRulings: Rulings, standingRulingActivity: Activity);

            var result = await service.RefineAsync(_kernel, GoalId);

            Assert.NotNull(provider.LastRequest);
            Assert.Equal(RefinementDisposition.Completed, result.Disposition);
            return result;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
