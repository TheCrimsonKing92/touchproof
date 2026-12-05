using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: host scenarios own their workspace, stores and model stub.
public sealed class StandingRulingAuthorPromptTests
{
    private const string Topic = "File Cache/v2";
    private const string ForkKind = "runtime";
    private const string Question = "What should key the cache?";
    private static readonly StandingRuling Ruling = new(
        "ruling-cache-identity", Question, "Use file identity.\nKeep the normalized path for display.",
        new([ForkKind], [Topic], "In-process file caching"), "source-answer", "source-goal", "cache-owner",
        new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task CoveredItem_RendersIdScopeFullDecisionAndCitationInstruction()
    {
        var input = await DispatchAsync(Topic, "file-cache-v2", Ruling);
        Assert.Equal(Ruling.Id, Assert.Single(input.CoveringRulings!).Id);
        Assert.NotNull(input.MatchingPrecedent);

        var prompt = ConductorAuthorPrompt.Render(input);

        Assert.Contains(Ruling.Id, prompt, StringComparison.Ordinal);
        Assert.Contains(Ruling.Scope.Description, prompt, StringComparison.Ordinal);
        Assert.Contains(Ruling.Decision, prompt, StringComparison.Ordinal);
        Assert.Contains(ConductorAuthorPrompt.CiteStandingRuling, prompt, StringComparison.Ordinal);
        Assert.Contains("ahead of conflicting precedent guidance", prompt, StringComparison.Ordinal);
        Assert.Contains(input.MatchingPrecedent.Choice, prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UncoveredItem_OmitsRulingTextAndInstructions()
    {
        var input = await DispatchAsync("different-topic", "different-topic", Ruling);
        Assert.Empty(input.CoveringRulings!);

        var prompt = ConductorAuthorPrompt.Render(input);

        Assert.Equal(ConductorAuthorPrompt.Render(input with { CoveringRulings = null }), prompt);
        Assert.DoesNotContain("Standing rulings", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(Ruling.Id, prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(Ruling.Scope.Description, prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(Ruling.Decision, prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(ConductorAuthorPrompt.CiteStandingRuling, prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(ConductorAuthorPrompt.EscalateConflictingRulings, prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task MissingOriginalTopic_DoesNotMatchSynthesizedCorrelationTopic(string? topic)
    {
        var ruling = Ruling with { Scope = Ruling.Scope with { TopicKeys = [ForkKind] } };
        var input = await DispatchAsync(topic, ForkKind, ruling);

        Assert.Equal(ForkKind, input.Item.ForkKind);
        Assert.Equal(Question, input.Item.Question);
        Assert.NotNull(input.MatchingPrecedent);
        Assert.Empty(input.CoveringRulings!);
        Assert.DoesNotContain(ruling.Id, ConductorAuthorPrompt.Render(input), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Author_RequiresOriginalTopicEvenWhenItEqualsTheRoutingTopic(bool legacySpec)
    {
        var ruling = Ruling with { Scope = Ruling.Scope with { TopicKeys = [ForkKind] } };
        var input = await DispatchAsync(ForkKind, ForkKind, ruling, legacySpec);

        if (legacySpec)
            Assert.Empty(input.CoveringRulings!);
        else
            Assert.Equal(ruling.Id, Assert.Single(input.CoveringRulings!).Id);
    }

    [Fact]
    public void ConflictingRulings_RenderBothDecisionsAndAskOwnerInstruction()
    {
        var other = Ruling with
        {
            Id = "ruling-cache-path",
            Decision = "Use the absolute path.\nPreserve case when comparing keys."
        };
        var item = new ConductorAuthorItem(OperatorAnswerTargetKind.Clarification, "item", "goal", Question, ForkKind);
        var input = new ConductorAuthorRoundInput(item, "Implement a file cache.", "File cache spec.",
            null, CoveringRulings: [Ruling, other]);

        var prompt = ConductorAuthorPrompt.Render(input);

        Assert.Contains(Ruling.Id, prompt, StringComparison.Ordinal);
        Assert.Contains(Ruling.Decision, prompt, StringComparison.Ordinal);
        Assert.Contains(other.Id, prompt, StringComparison.Ordinal);
        Assert.Contains(other.Decision, prompt, StringComparison.Ordinal);
        Assert.Contains(ConductorAuthorPrompt.EscalateConflictingRulings, prompt, StringComparison.Ordinal);
        Assert.Contains("return ask-owner and name the conflicting ruling ids", prompt, StringComparison.Ordinal);
    }

    private static async Task<ConductorAuthorRoundInput> DispatchAsync(
        string? topic, string correlationTopic, StandingRuling ruling, bool legacySpec = false)
    {
        var root = Directory.CreateTempSubdirectory("standing-ruling-author-").FullName;
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var precedents = new SpecRefinerPrecedentStore(workspace.SpecRefinerPrecedentsPath);
        var rulings = new StandingRulingStore(workspace.StandingRulingsPath);
        var model = new RecordingModel();
        var host = new ConductorAuthorHost(
            new ConductorAuthorClaimStore(Path.Combine(workspace.OrchestratorDirectory, "author-claims.db")),
            collaboration, model, SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory),
            precedents, _ => root, new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory),
            new ConductEventLogWriter(workspace.ConductEventsLogPath), standingRulings: rulings);
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = kernel.CreateGoal("Implement a file cache.");
            var json = JsonSerializer.Serialize(new
            {
                behavioralContract = "Cache the file result.",
                acceptanceCriteria = new[] { "Returns the cached file result." },
                verificationClass = "TestVerifiable",
                decisions = Array.Empty<object>(),
                forks = new[] { new
                {
                    kind = ForkKind, topicKey = topic, refinerConfidence = "low", blastRadius = "high",
                    question = Question, choice = "", rationale = "Operator decision needed."
                } }
            });
            var provider = new FakeSmokeProvider(text: $"```json\n{json}\n```", providerName: "fake-refiner");
            var catalog = new ModelFunctionCatalog([
                new ModelFunctionBinding(ModelFunctionPurposes.SpecRefiner, ModelLane.CheapApi,
                    new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
            ]);
            var refiner = new GoalRefinementService(new InMemoryModelProviderRegistry([provider]), catalog,
                collaboration, precedents, rawOutputDirectory: workspace.LogDirectory, standingRulings: rulings);

            var refinement = await refiner.RefineAsync(kernel, goal.Id);
            Assert.Equal(RefinementOutcome.AwaitingClarification, refinement.Outcome);
            var clarification = Assert.Single(await collaboration.ListAsync(goal.Id.Value));
            Assert.Equal($"spec-clarification:{goal.Id.Value}:{correlationTopic}", clarification.CorrelationKey);

            if (legacySpec)
            {
                // Older refinements kept the routing topic and omitted the original fork's blast radius.
                var question = Assert.Single(refinement.Spec.OpenQuestions);
                kernel.RecordGoalRefinement(goal.Id, refinement.Spec with
                {
                    OpenQuestions = [question with { TopicKey = correlationTopic, BlastRadius = null }]
                });
            }

            await precedents.RecordPrecedentAsync(ForkKind, "Use the normalized path as the key.", "Previous decision.");
            var recorded = await rulings.RecordAsync(ruling);
            Assert.True(recorded.Succeeded, recorded.Failure);

            host.ServiceTick(kernel);
            return await model.Input.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            host.Stop();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RecordingModel : IConductorAuthorModelRound
    {
        public TaskCompletionSource<ConductorAuthorRoundInput> Input { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> DispatchAsync(
            ConductorAuthorRoundInput input, string workingDirectory, CancellationToken cancellationToken)
        {
            Input.SetResult(input);
            return Task.FromResult("""{"kind":"ask-owner","question":"What should key the cache?","recommendation":"Review the cache policy."}""");
        }
    }
}
