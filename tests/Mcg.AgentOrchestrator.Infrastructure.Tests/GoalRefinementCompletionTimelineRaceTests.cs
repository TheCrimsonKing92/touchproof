using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using static InfrastructureTestSupport;

public sealed class GoalRefinementCompletionTimelineRaceTests
{
    private const string TickMessage = "Batch loop tick 8: escalated for operator clarification";
    private const string Question = "Which inventory feed should the importer trust?";
    private static readonly DateTimeOffset RefinementAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public Task AttachThenCheckpoint_PreAttachTickBaseline() =>
        RunAsync(async scenario =>
        {
            await scenario.AttachAsync();
            scenario.Checkpoint();
        });

    [Fact]
    public Task CheckpointThenAttach() =>
        RunAsync(async scenario =>
        {
            await scenario.AttachAsync(beforeAttachRead: () => scenario.Checkpoint());
        });

    [Fact]
    public Task CheckpointCommitsDuringAttach_CasRetry() =>
        RunAsync(async scenario =>
        {
            await scenario.AttachAsync(
                beforeFirstAttachWrite: () => scenario.Checkpoint(),
                expectedAttachAttempts: 2);
        });

    [Fact]
    public Task AttachThenCheckpoint_BaselineLoadedAfterAttach() =>
        RunAsync(async scenario =>
        {
            await scenario.AttachAsync();
            await scenario.AssertRefinementPresentBeforeCheckpointAsync();
            scenario.Checkpoint(loadBaselineAtSave: true);
        });

    private static async Task RunAsync(Func<Scenario, Task> run)
    {
        var root = CreateTempDirectory();
        try
        {
            var scenario = await Scenario.CreateAsync(root);
            await run(scenario);
            await scenario.AssertPersistedTimelineAsync();
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    private sealed class Scenario(
        OrchestratorWorkspace workspace,
        SqliteOrchestratorStateRepository repository,
        GoalLifecycleEventWriter writer,
        IModelProviderRegistry providers,
        GoalId goalId,
        GoalSnapshot preAttachBaseline,
        AgentOrchestratorKernel tickKernel)
    {
        private GoalSnapshotSaveResult? _firstSave;

        internal static async Task<Scenario> CreateAsync(string root)
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            // Refinement resolves the integration branch before evaluating brief gaps.
            var git = new FixtureRepositoryWriter(workspace.ExecutionDirectory);
            git.Initialize(workspace.IntegrationBranch);
            var baseRevision = git.WriteSnapshot(new Dictionary<string, byte[]>(), [], "Seed refinement base",
                new FixtureRepositoryWriter.Identity("Orchestrator Tests", "tests@example.com", RefinementAt));
            git.SelectTip(workspace.IntegrationBranch, baseRevision);

            Directory.CreateDirectory(workspace.OrchestratorDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(workspace.OrchestratorDirectory, "conductor-policy.json"),
                ConductorAutonomyPolicy.Conservative.ToJson());
            var provider = new FakeSmokeProvider(
                text: $$"""
                    ```json
                    {
                      "behavioralContract": "Import inventory from the selected feed.",
                      "acceptanceCriteria": [{"text": "The importer uses the selected feed.", "evidence_owner": "mystery"}],
                      "verificationClass": "TestVerifiable",
                      "decisions": [],
                      "forks": [{
                        "kind": "security", "topicKey": "inventory-feed", "refinerConfidence": "low",
                        "blastRadius": "high", "question": "{{Question}}", "choice": "",
                        "rationale": "The brief does not identify a trusted source."
                      }]
                    }
                    ```
                    """,
                providerName: "race-refiner");
            ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
                new ModelFunctionBinding(
                    ModelFunctionPurposes.SpecRefiner, ModelLane.CheapApi,
                    new ModelProfile(provider.ProviderName, "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
            ]));
            var seed = new AgentOrchestratorKernel(new FixedClock(RefinementAt.AddMinutes(-1)));
            var goalId = seed.CreateGoal("Import inventory from an operator-selected feed.").Id;
            var writer = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory, kernel: seed);
            seed.SetEventWriter(writer);
            GoalRefinementWorkCoordinator.RecordPending(seed, goalId);
            var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
            await repository.TransactWithOutboxAsync(
                (persisted, _) =>
                {
                    persisted.ReplaceGoalWithSnapshot(seed.ExportGoalSnapshot(goalId));
                    return Task.FromResult((
                        ShouldSave: true,
                        Result: true,
                        OutboxMessages: (IReadOnlyList<OrchestratorStateOutboxMessage>)[
                            GoalRefinementWorkCoordinator.CreateMessage(goalId)
                        ]));
                });

            var preAttachBaseline = await repository.LoadGoalAsync(goalId);
            Assert.NotNull(preAttachBaseline);
            var tickKernel = AgentOrchestratorKernel.FromSnapshot(
                (await repository.LoadAsync()).ExportSnapshot(), new FixedClock(RefinementAt.AddMinutes(1)));
            tickKernel.SetEventWriter(writer);
            return new Scenario(workspace, repository, writer, new InMemoryModelProviderRegistry([provider]),
                goalId, preAttachBaseline, tickKernel);
        }

        internal async Task AttachAsync(
            Action? beforeAttachRead = null,
            Action? beforeFirstAttachWrite = null,
            int expectedAttachAttempts = 1)
        {
            var attachRepository = new AttachRepository(repository, beforeAttachRead, beforeFirstAttachWrite);
            var processed = await GoalRefinementWorkCoordinator.ProcessAsync(
                attachRepository, workspace, providers, WorkerProfileCatalog.Default(), goalId);
            Assert.True(processed.Claimed);
            Assert.True(processed.Attached);
            Assert.Equal(expectedAttachAttempts, attachRepository.AttachAttempts);
        }

        internal void Checkpoint(bool loadBaselineAtSave = false)
        {
            var baselines = new Dictionary<string, GoalSnapshot>(StringComparer.Ordinal);
            if (!loadBaselineAtSave)
                baselines.Add(goalId.Value, preAttachBaseline);
            Assert.Null(tickKernel.GetGoal(goalId).RefinedSpec);
            tickKernel.RecordGoalPolicyDecision(goalId, TickMessage);
            var firstCheckpoint = true;

            IReadOnlyList<GoalSnapshotCheckpointResult> Save(
                AgentOrchestratorKernel checkpoint, IReadOnlyCollection<GoalId> changedIds)
            {
                var requests = CliPersistentStateRunner.BuildConductLoopCheckpointRequests(
                    checkpoint, changedIds, baselines, repository, workspace.SqliteStatePath,
                    containTransientBaselineLoads: true, out var holds);
                Assert.Empty(holds);
                var request = Assert.Single(requests);
                if (firstCheckpoint)
                {
                    firstCheckpoint = false;
                    Assert.Null(RefinedSpecSnapshotAccess.GetCurrent(request.Current));
                    Assert.Equal(loadBaselineAtSave, RefinedSpecSnapshotAccess.GetCurrent(request.Baseline) is not null);
                }

                var outcomes = repository.CheckpointGoalSnapshotsAsync(requests).GetAwaiter().GetResult();
                var outcome = Assert.Single(outcomes);
                Assert.True(outcome.IsDurable);
                Assert.NotNull(outcome.SaveResult);
                var persisted = outcome.SaveResult.PersistedSnapshot;
                Assert.NotNull(persisted);
                _firstSave ??= outcome.SaveResult;
                CliPersistentStateRunner.RebaseCheckpointAfterDurableSave(checkpoint, outcome.SaveResult);
                baselines[outcome.GoalId] = persisted;
                return outcomes;
            }

            Assert.True(GoalPolicyDecisionCheckpoint.Persist(
                tickKernel, [goalId], decisions: null, Save, (_, ids) => ids,
                message => Assert.Fail(message)));
        }

        internal async Task AssertRefinementPresentBeforeCheckpointAsync()
        {
            var goal = (await repository.LoadAsync()).GetGoal(goalId);
            Assert.NotNull(goal.RefinedSpec);
            var decisions = RefinementDecisions(ReadLog());
            foreach (var decision in decisions)
                Assert.Single(goal.Timeline, entry => StateLogEntry.FromProgressEvent(entry) == decision);
        }

        internal async Task AssertPersistedTimelineAsync()
        {
            var goal = await repository.LoadGoalAsync(goalId);
            Assert.NotNull(goal);
            // Loading a kernel sorts the timeline, which can hide an out-of-order write.
            var stored = goal.Timeline.Select(entry =>
                new StateLogEntry(entry.Kind.ToString(), entry.OccurredAt.UtcTicks, entry.Message, entry.TaskId)).ToArray();
            var logged = ReadLog();
            var tick = Assert.Single(logged, line =>
                line.Entry.Kind == nameof(ProgressKind.GoalPolicyDecision) && line.Entry.Message == TickMessage).Entry;
            var decisions = RefinementDecisions(logged);
            Assert.All(decisions, decision => Assert.True(decision.OccurredAtUtcTicks < tick.OccurredAtUtcTicks));

            var expected = decisions.Append(tick).ToArray();
            var persisted = stored.Where(expected.Contains).ToArray();
            var report = StateLogDivergenceComparer.Compare(stored, logged);
            Assert.True(expected.SequenceEqual(persisted) && report.Lost == 0 && report.Repeated == 0,
                $"Checkpoint: {_firstSave?.Disposition} ({_firstSave?.Message}){Environment.NewLine}" +
                $"{report.FormatDetail(goalId.Value)}{Environment.NewLine}" +
                $"Expected: {string.Join(" | ", expected.Select(entry => entry.Message))}{Environment.NewLine}" +
                $"Stored: {string.Join(" | ", persisted.Select(entry => entry.Message))}");
            var refinedSpec = RefinedSpecSnapshotAccess.GetCurrent(goal);
            Assert.NotNull(refinedSpec);
            Assert.Contains(refinedSpec.OpenQuestions, question => question.Question == Question && question.Status == "Open");
        }

        private StateLogLine[] ReadLog() => File.ReadLines(writer.EventFilePath(goalId))
            .Select(StateLogDivergenceComparer.ParseLine).OfType<StateLogLine>().ToArray();

        private static StateLogEntry[] RefinementDecisions(IEnumerable<StateLogLine> logged)
        {
            var decisions = logged.Select(line => line.Entry)
                .Where(entry => entry.Kind == nameof(ProgressKind.GoalPolicyDecision) &&
                    entry.Message != GoalRefinementWorkCoordinator.PendingPolicyReceipt && entry.Message != TickMessage)
                .ToArray();
            Assert.Collection(decisions,
                entry => Assert.StartsWith("Spec refiner raw output:", entry.Message, StringComparison.Ordinal),
                entry => Assert.StartsWith("Spec refiner parse diagnostic:", entry.Message, StringComparison.Ordinal),
                entry => Assert.StartsWith("Spec refiner ask policy: gaps_asked=0; feasibility_security_asked=1;",
                    entry.Message, StringComparison.Ordinal),
                entry => Assert.StartsWith("spec_refinement outcome=completed clarification=pending",
                    entry.Message, StringComparison.Ordinal));
            return decisions;
        }
    }

    private sealed class FixedClock(DateTimeOffset timestamp) : IClock
    {
        public DateTimeOffset UtcNow => timestamp;
    }

    // Only the attach boundary is intercepted. SQLite still owns the load, version check, retry, and commit.
    private sealed class AttachRepository(
        SqliteOrchestratorStateRepository inner,
        Action? beforeAttachRead,
        Action? beforeFirstAttachWrite) : IOrchestratorStateOutboxRepository
    {
        internal int AttachAttempts { get; private set; }

        public async Task<AgentOrchestratorKernel> LoadAsync(CancellationToken cancellationToken) =>
            AgentOrchestratorKernel.FromSnapshot(
                (await inner.LoadAsync(cancellationToken)).ExportSnapshot(), new FixedClock(RefinementAt));

        public Task<T> TransactGoalAsync<T>(GoalId id,
            Func<GoalSnapshot?, CancellationToken, Task<(bool ShouldSave, GoalSnapshot? NewSnapshot, T Result)>> transaction,
            CancellationToken cancellationToken)
        {
            beforeAttachRead?.Invoke();
            return inner.TransactGoalAsync(id, async (current, token) =>
            {
                var candidate = await transaction(current, token);
                AttachAttempts++;
                if (AttachAttempts == 1)
                    beforeFirstAttachWrite?.Invoke();
                return candidate;
            }, cancellationToken);
        }

        public Task<bool> TryProcessOutboxMessageAsync(string id,
            Func<OrchestratorStateOutboxMessage, CancellationToken, Task<OrchestratorStateOutboxProcessingResult>> processor,
            CancellationToken cancellationToken) => inner.TryProcessOutboxMessageAsync(id, processor, cancellationToken);

        public Task<AgentOrchestratorKernel> LoadGoalsAsync(IReadOnlyCollection<GoalId> ids, CancellationToken token) =>
            inner.LoadGoalsAsync(ids, token);
        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken token) => inner.ListGoalMetadataAsync(token);
        public Task SaveAsync(AgentOrchestratorKernel kernel, CancellationToken token) => inner.SaveAsync(kernel, token);
        public Task<IReadOnlyList<GoalId>> ListGoalIdsWithCompletedHumanInputAsync(IReadOnlyCollection<GoalId> ids, CancellationToken token) =>
            inner.ListGoalIdsWithCompletedHumanInputAsync(ids, token);
        public Task<IReadOnlyList<ModelFitHistoryRow>> ListModelFitHistoryAsync(CancellationToken token) =>
            inner.ListModelFitHistoryAsync(token);
        public Task<ModelFitBestFit?> QueryBestFitForRoleAsync(AgentRole role, CancellationToken token) =>
            inner.QueryBestFitForRoleAsync(role, token);
        public Task<T> TransactAsync<T>(Func<AgentOrchestratorKernel, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
            CancellationToken token) => inner.TransactAsync(transaction, token);
        public Task<T> TransactAsync<T>(Func<AgentOrchestratorKernel, Func<Task>, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
            CancellationToken token) => inner.TransactAsync(transaction, token);
        public Task<GoalSnapshot?> LoadGoalAsync(GoalId id, CancellationToken token) => inner.LoadGoalAsync(id, token);
        public Task SaveGoalSnapshotsAsync(IReadOnlyCollection<GoalSnapshot> goals, CancellationToken token) =>
            inner.SaveGoalSnapshotsAsync(goals, token);
        public Task<T> TransactWithOutboxAsync<T>(
            Func<AgentOrchestratorKernel, CancellationToken, Task<(bool ShouldSave, T Result, IReadOnlyList<OrchestratorStateOutboxMessage> OutboxMessages)>> transaction,
            CancellationToken token) => inner.TransactWithOutboxAsync(transaction, token);
        public Task<IReadOnlyList<OrchestratorStateOutboxMessage>> ListOutboxMessagesAsync(string kind, CancellationToken token) =>
            inner.ListOutboxMessagesAsync(kind, token);
    }
}
