using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its kernel, fixed clock, and SQLite databases.
public sealed class CriterionEvidenceBindPublicationIntentTests
{
    private const string Actor = "landing-operator";
    private const string Reason = "Recover the runtime observation duty";
    private static readonly string OlderCandidate = new('a', 40);
    private static readonly DateTimeOffset PromotionTime = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly FixedClock Clock = new(PromotionTime.AddMinutes(5));

    [Fact]
    public async Task Execute_StoredPromotionFact_BindsOnceAndEnablesObservation()
    {
        using var fixture = new Fixture();
        await fixture.Repository.SaveAsync(fixture.Kernel);
        fixture.Repository.RecordPromotionFacts([fixture.Publication]);
        var original = fixture.Duty;
        Assert.Equal(OlderCandidate, original.ExpectedCandidateSha);
        Assert.Null(original.Publication);
        var submitted = await fixture.EnqueueBinding("bind", "bind-key");

        Assert.True(fixture.Coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        await fixture.PersistAndReload();

        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Store.GetAsync(submitted.Id))!.Status);
        var bound = fixture.Duty;
        Assert.Equal(fixture.Publication, bound.Publication);
        Assert.Equal(fixture.Publication.CandidateRevision, bound.ExpectedCandidateSha);
        Assert.Equal($"{original.Provenance}; publication bound to landing by {Actor} at {Clock.UtcNow:u}; reason={Reason}",
            bound.Provenance);

        var replay = await fixture.EnqueueBinding("replay", "bind-key");
        Assert.Equal(submitted.Id, replay.Id);
        var beforeReplay = JsonSerializer.Serialize(bound);
        Assert.False(fixture.Coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        Assert.Equal(beforeReplay, JsonSerializer.Serialize(fixture.Duty));

        var observation = new CriterionPostLandingObservation(fixture.Publication.PromotedMainRevision, bound.ObservationScope!,
            "deployment", "Verified the running artifact", PromotionTime.AddMinutes(1), PromotionTime.AddMinutes(2),
            ActivationAttested: true, GoalId: fixture.Goal.Id.Value, ObligationId: bound.Id);
        var receipt = new CriterionEvidenceReceiptOperatorIntentPayload(bound.Id, bound.Owner, fixture.Publication.CandidateRevision,
            "runtime-receipt", bound.RequiredScope, true, "Checked runtime condition", observation);
        var recorded = await fixture.Enqueue(OperatorIntentVerbs.CriterionEvidenceRecord, "record", "record-key", receipt);

        Assert.True(fixture.Coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        await fixture.PersistAndReload();

        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Store.GetAsync(recorded.Id))!.Status);
        Assert.Equal(CriterionEvidenceState.Satisfied, fixture.Duty.State);
        Assert.Equal(observation, fixture.Duty.Observation);
    }

    [Fact]
    public async Task Execute_MissingPromotionFact_RejectsAndLeavesDutyUnchanged()
    {
        using var fixture = new Fixture();
        await fixture.Repository.SaveAsync(fixture.Kernel);
        var before = JsonSerializer.Serialize(fixture.Duty);
        var intent = await fixture.EnqueueBinding("missing-fact", "missing-fact-key");

        Assert.False(fixture.Coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);

        var rejected = (await fixture.Store.GetAsync(intent.Id))!;
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        Assert.Contains("no stored promotion fact", rejected.Outcome, StringComparison.Ordinal);
        Assert.Equal(before, JsonSerializer.Serialize(fixture.Duty));
    }

    private sealed record FixedClock(DateTimeOffset UtcNow) : IClock;

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("bind-publication-intent-").FullName;
        private readonly GoalId _goalId;

        public Fixture()
        {
            var workspace = OrchestratorWorkspace.ForDirectory(_root);
            Repository = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
            Store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
            Coordinator = new OperatorIntentCoordinator(Store, utcNow: () => Clock.UtcNow)
            {
                ReadPromotionFact = goalId => Repository.ReadPromotionFactAsync(goalId).GetAwaiter().GetResult()
            };

            const string criterion = "Observe activated behavior";
            Kernel = new AgentOrchestratorKernel(new FixedClock(PromotionTime.AddMinutes(-1)));
            _goalId = Kernel.CreateGoal("Observe after landing").Id;
            Kernel.RecordGoalRefinement(_goalId, new RefinedSpec("Observe", [criterion], VerificationClass.RealWorldDependent, [], [])
            {
                OperatorOwnedAcceptanceCriteria = [criterion],
                CriterionEvidenceDeclarations = [new(criterion, CriterionEvidencePhase.PostLanding,
                    new(CriterionObservationKind.Runtime, criterion, "runtime"), Atomic: true)]
            });
            var snapshot = Kernel.ExportGoalSnapshot(_goalId);
            var duty = Assert.Single(snapshot.CriterionEvidenceObligations!);
            Kernel.ReplaceGoalWithSnapshot(snapshot with
            {
                Status = GoalStatus.Completed,
                CriterionEvidenceObligations = [duty with { ExpectedCandidateSha = OlderCandidate }]
            });
            Publication = new GoalPromotionFact(_goalId.Value, new string('b', 40), new string('c', 40), new string('d', 40),
                PromotionTime, GoalPromotionFact.SoloProvenance);
        }

        public SqliteOrchestratorStateRepository Repository { get; }
        public SqliteOperatorIntentStore Store { get; }
        public OperatorIntentCoordinator Coordinator { get; }
        public AgentOrchestratorKernel Kernel { get; private set; }
        public Goal Goal => Kernel.GetGoal(_goalId);
        public CriterionEvidenceObligation Duty => Assert.Single(Goal.CriterionEvidenceObligations);
        public GoalPromotionFact Publication { get; }

        public Task<OperatorIntentRecord> EnqueueBinding(string id, string key) =>
            Enqueue(OperatorIntentVerbs.CriterionEvidenceBindPublication, id, key,
                new CriterionEvidenceBindPublicationOperatorIntentPayload(Duty.Id, Reason));

        public Task<OperatorIntentRecord> Enqueue<T>(string verb, string id, string key, T payload) =>
            Store.EnqueueAsync(new OperatorIntentRecord(id, key, verb, _goalId.Value, null,
                JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [], Actor, "cli", "local-process",
                Clock.UtcNow, ActorKind: OperatorActorKind.Human));

        public async Task PersistAndReload()
        {
            await Repository.SaveAsync(Kernel);
            Coordinator.CompletePersisted([_goalId]);
            var snapshot = (await Repository.LoadGoalAsync(_goalId))!;
            Kernel = AgentOrchestratorKernel.FromSnapshot(new OrchestratorSnapshot([snapshot], []), Clock);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
