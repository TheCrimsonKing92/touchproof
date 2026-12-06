using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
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

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Apply_PinnedDuties_BindsOnlyNamedDuty(bool offline, bool withFollowingObservation)
    {
        using var fixture = new Fixture(pinnedToPublication: true);
        var target = fixture.Duty;
        var sibling = fixture.Goal.CriterionEvidenceObligations[1];
        Assert.Equal(fixture.Publication.CandidateRevision, target.ExpectedCandidateSha);
        Assert.Equal(fixture.Publication.CandidateRevision, sibling.ExpectedCandidateSha);
        Assert.Null(target.Publication);
        Assert.Null(sibling.Publication);
        await fixture.Repository.SaveAsync(fixture.Kernel);
        fixture.Repository.RecordPromotionFacts([fixture.Publication]);

        var bind = await fixture.EnqueueBinding("bind", "bind-key");
        OperatorIntentRecord? record = null;
        if (withFollowingObservation)
        {
            var observation = new CriterionPostLandingObservation(fixture.Publication.PromotedMainRevision,
                target.ObservationScope!, "deployment", "Verified the running artifact", PromotionTime.AddMinutes(1),
                PromotionTime.AddMinutes(2), ActivationAttested: true, GoalId: fixture.Goal.Id.Value, ObligationId: target.Id);
            record = await fixture.Enqueue(OperatorIntentVerbs.CriterionEvidenceRecord, "observation", "observation-key",
                new CriterionEvidenceReceiptOperatorIntentPayload(target.Id, target.Owner, fixture.Publication.CandidateRevision,
                    "runtime-receipt", target.RequiredScope, true, "Checked runtime condition", observation),
                submittedAt: Clock.UtcNow.AddSeconds(1));
        }

        if (offline)
            Assert.IsType<OperatorIntentOfflineOutcome.Applied>(await fixture.ApplyOffline());
        else
            Assert.Contains(fixture.Goal.Id, (await fixture.ApplyTick()).ChangedGoalIds);

        await fixture.Reload();
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Store.GetAsync(bind.Id))!.Status);
        Assert.Equal(fixture.Publication, fixture.Duty.Publication);
        Assert.Equal($"{target.Provenance}; publication bound to landing by {Actor} at {Clock.UtcNow:u}; reason={Reason}",
            fixture.Duty.Provenance);
        Assert.Equal(sibling, fixture.Goal.CriterionEvidenceObligations[1]);

        if (record is not null)
        {
            Assert.Equal(OperatorIntentStatus.Pending, (await fixture.Store.GetAsync(record.Id))!.Status);
            return;
        }

        var beforeReplay = JsonSerializer.Serialize(fixture.Goal.CriterionEvidenceObligations);
        Assert.Equal(bind.Id, (await fixture.EnqueueBinding("replay", "bind-key")).Id);
        if (offline)
            Assert.IsType<OperatorIntentOfflineOutcome.NothingPending>(await fixture.ApplyOffline());
        else
            Assert.Empty((await fixture.ApplyTick()).ChangedGoalIds);
        await fixture.Reload();
        Assert.Equal(beforeReplay, JsonSerializer.Serialize(fixture.Goal.CriterionEvidenceObligations));
    }

    private sealed record FixedClock(DateTimeOffset UtcNow) : IClock;

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("bind-publication-intent-").FullName;
        private readonly GoalId _goalId;

        public Fixture(bool pinnedToPublication = false)
        {
            Workspace = OrchestratorWorkspace.ForDirectory(_root);
            Repository = InfrastructureTestSupport.CreateMigratedStateRepository(Workspace.SqliteStatePath);
            Store = SqliteOperatorIntentStore.ForDirectories(Workspace.OrchestratorDirectory, Workspace.LogDirectory);
            Coordinator = new OperatorIntentCoordinator(Store, utcNow: () => Clock.UtcNow)
            {
                ReadPromotionFact = goalId => Repository.ReadPromotionFactAsync(goalId).GetAwaiter().GetResult()
            };

            const string criterion = "Observe activated behavior";
            string[] criteria = pinnedToPublication ? [criterion, "Observe sibling behavior"] : [criterion];
            Kernel = new AgentOrchestratorKernel(new FixedClock(PromotionTime.AddMinutes(-1)));
            _goalId = Kernel.CreateGoal("Observe after landing").Id;
            Publication = new GoalPromotionFact(_goalId.Value, new string('b', 40), new string('c', 40), new string('d', 40),
                PromotionTime, GoalPromotionFact.SoloProvenance);
            Kernel.RecordGoalRefinement(_goalId, new RefinedSpec("Observe", criteria, VerificationClass.RealWorldDependent, [], [])
            {
                OperatorOwnedAcceptanceCriteria = criteria,
                CriterionEvidenceDeclarations = criteria.Select(item => new CriterionEvidenceDeclaration(item, CriterionEvidencePhase.PostLanding,
                    new(CriterionObservationKind.Runtime, item, "runtime"), Atomic: true)).ToArray()
            });
            var snapshot = Kernel.ExportGoalSnapshot(_goalId);
            var candidate = pinnedToPublication ? Publication.CandidateRevision : OlderCandidate;
            Kernel.ReplaceGoalWithSnapshot(snapshot with
            {
                Status = GoalStatus.Completed,
                CriterionEvidenceObligations = snapshot.CriterionEvidenceObligations!
                    .Select(duty => duty with { ExpectedCandidateSha = candidate }).ToArray()
            });
        }

        public OrchestratorWorkspace Workspace { get; }
        public SqliteOrchestratorStateRepository Repository { get; }
        public SqliteOperatorIntentStore Store { get; }
        public OperatorIntentCoordinator Coordinator { get; }
        public AgentOrchestratorKernel Kernel { get; private set; }
        public Goal Goal => Kernel.GetGoal(_goalId);
        public CriterionEvidenceObligation Duty => Goal.CriterionEvidenceObligations[0];
        public GoalPromotionFact Publication { get; }

        public Task<OperatorIntentRecord> EnqueueBinding(string id, string key) =>
            Enqueue(OperatorIntentVerbs.CriterionEvidenceBindPublication, id, key,
                new CriterionEvidenceBindPublicationOperatorIntentPayload(Duty.Id, Reason));

        public Task<OperatorIntentRecord> Enqueue<T>(string verb, string id, string key, T payload, DateTimeOffset? submittedAt = null) =>
            Store.EnqueueAsync(new OperatorIntentRecord(id, key, verb, _goalId.Value, null,
                JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [], Actor, "cli", "local-process",
                submittedAt ?? Clock.UtcNow, ActorKind: OperatorActorKind.Human));

        public Task<OperatorIntentOfflineOutcome> ApplyOffline() =>
            OperatorIntentGoalApplication.ApplyOffline(Workspace, Repository, Coordinator,
                new ConductorParallelAcceptanceAttemptCoordinator(Path.Combine(Workspace.OrchestratorDirectory, "attempts"),
                    Workspace.IntegrationBranch, Workspace.ExecutionDirectory), _goalId);

        public async Task<ConductorOperatorIntentBoundary.Result> ApplyTick()
        {
            var context = new CliExecutionContext(Kernel, Workspace, new InMemoryModelProviderRegistry([]),
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), currentGoal: null,
                loadOperatorIntentTargets: ids => Repository.LoadGoalsAsync(ids).GetAwaiter().GetResult());
            var runner = new BackgroundDispatchRunner(isStillRunning: _ => false);
            var observations = new Dictionary<string, ConductorGoalReloadObservation>();
            var result = ConductorOperatorIntentBoundary.Apply(Kernel, ConductorBatchLoopTestsStepLedger.FixtureDriver(),
                onlyGoalId: _goalId.Value, new Dictionary<string, GoalSnapshotCheckpointResult>(), Coordinator,
                (kernel, goalId, skipGoalPreparation) => OperatorIntentTargetPreparation.PrepareOperatorIntentTarget(
                    context, kernel, goalId, runner, observations,
                    gitRunner: (_, _) => throw new InvalidOperationException("Unexpected git probe."),
                    skipGoalPreparation: skipGoalPreparation),
                goalId => observations[goalId]);
            if (result.ChangedGoalIds.Contains(_goalId))
                await PersistAndReload();
            return result;
        }

        public async Task PersistAndReload()
        {
            await Repository.SaveAsync(Kernel);
            Coordinator.CompletePersisted([_goalId]);
            await Reload();
        }

        public async Task Reload()
        {
            var snapshot = (await Repository.LoadGoalAsync(_goalId))!;
            Kernel = AgentOrchestratorKernel.FromSnapshot(new OrchestratorSnapshot([snapshot], []), Clock);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
