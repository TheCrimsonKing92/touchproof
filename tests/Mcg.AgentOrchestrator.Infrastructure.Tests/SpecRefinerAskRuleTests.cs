using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each scenario owns its fake collaborators and raw-output directory.
public sealed class SpecRefinerAskRuleTests
{
    [Fact]
    public async Task CompleteBriefConservativeHighStakesForksAreDecidedAndNotHeld()
    {
        var forks = new[]
        {
            new Fork("external-contract", "Which contract?", "Use the existing contract."),
            new Fork("reversibility", "How should rollback work?", "Keep the previous version."),
            new Fork("architecture", "Where should the code live?", "Use the existing service.")
        };
        using var scenario = new Scenario(Scenario.CompleteBrief, forks);

        var result = await scenario.Refine();

        Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        Assert.Empty(result.Spec.OpenQuestions);
        Assert.Empty(scenario.Collaboration.Items);
        Assert.Equal(GoalRefinementReadiness.Ready, GoalRefinementGate.Evaluate(
            scenario.Goal, null, new GoalRefinementClarificationFacts(scenario.Collaboration.Items)).Readiness);
        Assert.Equal(forks.Length, result.Spec.Decisions.Count);
        foreach (var fork in forks)
        {
            var decision = Assert.Single(result.Spec.Decisions, item => item.Question == fork.Question);
            Assert.Equal(fork.Choice, decision.Choice);
            Assert.Contains($"kind={fork.Kind}; confidence=high; blastRadius=high", decision.Rationale);
        }
    }

    [Fact]
    public async Task FeasibilityAndSecurityForksStillAskOnCompleteBrief()
    {
        using var scenario = new Scenario(Scenario.InfeasibleBrief,
            [new Fork(" SeCuRiTy ", "Which credential boundary applies?", "Use the existing boundary.", "low")]);

        var result = await scenario.Refine();

        Assert.Equal(RefinementOutcome.AwaitingClarification, result.Outcome);
        Assert.Equal(2, result.Spec.OpenQuestions.Count);
        Assert.All(result.Spec.OpenQuestions, question => Assert.Equal("Open", question.Status));
        Assert.Contains(result.Spec.OpenQuestions, question => question.ForkKind == "feasibility" &&
            question.Criterion!.StartsWith(Scenario.InfeasibleCriterion, StringComparison.Ordinal));
        Assert.Contains(result.Spec.OpenQuestions, question =>
            question.ForkKind.Equals("security", StringComparison.OrdinalIgnoreCase) &&
            question.Question == "Which credential boundary applies?");
        Assert.Equal(result.Spec.OpenQuestions.Select(question => question.Id),
            scenario.Collaboration.Items.Select(item => item.CorrelationKey));
    }

    [Theory]
    [InlineData("security-sensitive", true)]
    [InlineData("security-review", false)]
    [InlineData("architecture", false)]
    public void KindAloneControlsAskEligibility(string kind, bool asks)
    {
        var fork = new SpecRefinementFork(kind, "low", "high", "Which security boundary applies?", "Default", "Reason");
        var expected = asks ? SpecForkDisposition.Ask : SpecForkDisposition.Decide;
        Assert.Equal(expected, SpecRefinerPlanner.ClassifyFork(fork, ConductorAutonomyPolicy.Manual));
        Assert.Equal(expected, SpecRefinerPlanner.ClassifyFork(fork, ConductorAutonomyPolicy.Permissive with { Name = "full-auto" }));
    }

    internal sealed record Fork(string Kind, string Question, string Choice, string BlastRadius = "high");

    internal sealed class Scenario : IDisposable
    {
        internal const string Revision = "31a790fdcc03be81cac8bffab463486359df88d5f";
        internal const string CompletedCriterion = "The result is returned.";
        internal const string InfeasibleCriterion = "Measure before/after gate makespan on this host while the machine is idle.";
        internal static string InfeasibleBrief => CompleteBrief.Replace(CompletedCriterion, InfeasibleCriterion, StringComparison.Ordinal);
        internal const string CompleteBrief = """
            ## Measured premise
            - The current code is in `src/Service.cs:2`.

            ## What to build
            1. Update `src/Service.cs`.

            ## Acceptance criteria
            1. The result is returned. Developer owns; Acceptance executes. TEST-VERIFIABLE.

            ## Scope
            - `src/Service.cs`
            """;

        private readonly string _root = Path.Combine(Path.GetTempPath(), $"ask-rule-{Guid.NewGuid():N}");
        private readonly GoalRefinementService _service;
        internal FakeCollaborationItemStore Collaboration { get; } = new();
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal Goal Goal { get; }

        internal Scenario(string brief, Fork[]? forks = null)
        {
            var output = JsonSerializer.Serialize(new
            {
                behavioralContract = "Return the configured result.",
                acceptanceCriteria = AcceptanceCriteriaParser.ParseDeclared(brief).Select((text, index) => new
                {
                    text, declared_index = index + 1
                }),
                verificationClass = "TestVerifiable",
                decisions = Array.Empty<object>(),
                forks = (forks ?? []).Select((fork, index) => new
                {
                    kind = fork.Kind,
                    topicKey = $"fork-{index}",
                    refinerConfidence = "high",
                    blastRadius = fork.BlastRadius,
                    question = fork.Question,
                    choice = fork.Choice,
                    rationale = "Prefer the existing behavior."
                })
            });
            var registry = new InMemoryModelProviderRegistry([new FakeSmokeProvider(text: output, providerName: "fake-refiner")]);
            var catalog = new ModelFunctionCatalog([
                new ModelFunctionBinding(ModelFunctionPurposes.SpecRefiner, ModelLane.CheapApi,
                    new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
            ]);
            Directory.CreateDirectory(_root);
            _service = new GoalRefinementService(registry, catalog, Collaboration,
                new SpecRefinerPrecedentStore(Path.Combine(_root, "precedents.json")),
                rawOutputDirectory: Path.Combine(_root, "logs"), briefGapRepository: new Repository());
            Goal = Kernel.CreateGoal(brief);
        }

        internal Task<RefinementResult> Refine() => _service.RefineAsync(Kernel, Goal.Id, ConductorAutonomyPolicy.Conservative);

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private sealed class Repository : IBriefGapRepository
        {
            public string ResolveBaseRevision() => Revision;

            public BriefPathKind GetPathKind(string revision, string path)
            {
                Assert.Equal(Revision, revision);
                return path switch
                {
                    "src/Service.cs" or "src/Other.cs" => BriefPathKind.File,
                    "src" => BriefPathKind.Directory,
                    _ => BriefPathKind.Missing
                };
            }

            public int? TrackedLineCount(string revision, string path) =>
                GetPathKind(revision, path) == BriefPathKind.File ? 20 : null;
        }
    }
}
