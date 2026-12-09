using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: host scenarios own their workspace, stores and model stub.
public sealed class StandingRulingAuthorPromptTests
{
    private const string Topic = "File Cache/v2";
    private const string ForkKind = "security";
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

    [Theory]
    [InlineData("Use file identity (`ruling-cache-identity`, [ruling-cache-secondary]). See `ruling-cache-identity`.", true)]
    [InlineData("Use file identity.", false)]
    [InlineData("Use file identity. See xruling-cache-identity and ruling-cache-secondary2.", false)]
    [InlineData("Use file identity. See `RULING-CACHE-IDENTITY` and `ruling-cache-uncovered`.", false)]
    public async Task SubmittedAnswer_RecordsOnlyDistinctCoveringCitations(string text, bool citesCoveringIds)
    {
        var second = Ruling with { Id = "ruling-cache-secondary" };
        var uncovered = Ruling with { Id = "ruling-cache-uncovered", Scope = Ruling.Scope with { TopicKeys = ["other"] } };

        var result = await RunAuthorAsync(Topic, "file-cache-v2", [Ruling, second, uncovered], answerText: text);

        Assert.Equal(new[] { Ruling.Id, second.Id }, result.Input.CoveringRulings!.Select(ruling => ruling.Id));
        string[] expectedIds = citesCoveringIds ? [Ruling.Id, second.Id] : [];
        Assert.Equal(expectedIds, result.Activity.Select(entry => entry.RulingId));
        Assert.All(result.Activity, entry =>
        {
            Assert.Equal(StandingRulingActivityKind.Applied, entry.Kind);
            Assert.Equal(result.Input.Item.GoalId, entry.GoalId);
            Assert.Equal($"spec-clarification:{entry.GoalId}:file-cache-v2", entry.CorrelationKey);
        });
    }

    [Fact]
    public async Task RecoveredAnswer_UsesCoverageProvidedAtDispatch()
    {
        var added = Ruling with { Id = "ruling-added-later" };
        var result = await RunAuthorAsync(Topic, "file-cache-v2", [Ruling],
            answerText: $"Use file identity ({Ruling.Id}, {added.Id}).",
            beforeAnswer: async rulings =>
            {
                var retirement = await rulings.RetireAsync(Ruling.Id, "Replaced after dispatch.");
                Assert.True(retirement.Succeeded, retirement.Failure);
                var recorded = await rulings.RecordAsync(added);
                Assert.True(recorded.Succeeded, recorded.Failure);
            });

        var applied = Assert.Single(result.Activity);
        Assert.Equal(Ruling.Id, applied.RulingId);
    }

    private static async Task<ConductorAuthorRoundInput> DispatchAsync(
        string? topic, string correlationTopic, StandingRuling ruling, bool legacySpec = false) =>
        (await RunAuthorAsync(topic, correlationTopic, [ruling], legacySpec)).Input;

    private static async Task<(ConductorAuthorRoundInput Input, IReadOnlyList<StandingRulingActivity> Activity)> RunAuthorAsync(
        string? topic, string correlationTopic, IReadOnlyList<StandingRuling> initialRulings, bool legacySpec = false,
        string? answerText = null, Func<StandingRulingStore, Task>? beforeAnswer = null)
    {
        var root = Directory.CreateTempSubdirectory("standing-ruling-author-").FullName;
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var precedents = new SpecRefinerPrecedentStore(workspace.SpecRefinerPrecedentsPath);
        var rulings = new StandingRulingStore(workspace.StandingRulingsPath);
        var activity = new StandingRulingActivityLog(workspace.StandingRulingActivityPath);
        var model = new RecordingModel();
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        ConductorAuthorHost CreateHost() => new(
            new ConductorAuthorClaimStore(Path.Combine(workspace.OrchestratorDirectory, "author-claims.db")),
            collaboration, model, intents,
            precedents, _ => root, new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory),
            new ConductEventLogWriter(workspace.ConductEventsLogPath), standingRulings: rulings, standingRulingActivity: activity);
        var host = CreateHost();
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
            foreach (var ruling in initialRulings)
            {
                var recorded = await rulings.RecordAsync(ruling);
                Assert.True(recorded.Succeeded, recorded.Failure);
            }

            host.ServiceTick(kernel);
            var input = await model.Input.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if (answerText is null)
                return (input, []);

            if (beforeAnswer is not null)
                await beforeAnswer(rulings);
            model.Output.SetResult(JsonSerializer.Serialize(new
            {
                kind = "answer", text = answerText, evidenceReferences = new[] { "src/Cache.cs:1" }
            }));
            await Task.WhenAll(host.CurrentRounds).WaitAsync(TimeSpan.FromSeconds(30));

            if (beforeAnswer is not null)
            {
                host.Stop();
                host = CreateHost();
            }
            host.ServiceTick(kernel);
            var intent = Assert.Single(await intents.ListForGoalAsync(goal.Id.Value, int.MaxValue));
            Assert.Equal(OperatorIntentVerbs.Answer, intent.Verb);
            return (input, await activity.ListAllAsync());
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
        public TaskCompletionSource<string> Output { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> DispatchAsync(
            ConductorAuthorRoundInput input, string workingDirectory, CancellationToken cancellationToken)
        {
            Input.SetResult(input);
            return Output.Task.WaitAsync(cancellationToken);
        }
    }
}
