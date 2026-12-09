using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each case owns a migrated database, workspace and provider; CLI output
// uses the existing AsyncLocal console router. No process or environment hooks are changed.
public sealed class ReviseAfterRefinementFailureTests : CliCommandTestBase
{
    private protected override bool UsesGit => false;

    private const string OriginalCriterion = "Original criterion. Developer owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string RevisedCriterion = "Revised criterion. Developer owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string OriginalBrief = "Original failure-only sentence.\n\n## Acceptance criteria\n\n1. " + OriginalCriterion;
    private const string RevisedBrief = "Revised recovery-only sentence.\n\n## Acceptance criteria\n\n1. " + RevisedCriterion;
    private const string ProviderName = "revision-regression-refiner";
    private const string GoodResponse = $$"""
        {"behavioralContract":"New contract","acceptanceCriteria":[{"text":"{{RevisedCriterion}}","phase":"PreLanding","declared_index":1}],"verificationClass":"TestVerifiable","decisions":[],"forks":[]}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRowBecomesPendingAndNextAttemptReadsRevisedBrief(bool joined)
    {
        var scenario = await CreateScenarioAsync();
        var badProvider = new RecordingProvider("""
            {"behavioralContract":"Old contract","acceptanceCriteria":[{"text":"Unmatched model criterion","phase":"PreLanding"}],"verificationClass":"TestVerifiable","decisions":[],"forks":[]}
            """);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAsync(scenario, badProvider));
        var failureLines = failure.Message.Split(Environment.NewLine);
        Assert.Collection(failureLines,
            diagnostic =>
            {
                Assert.StartsWith("SPEC_REFINEMENT_FAILED", diagnostic, StringComparison.Ordinal);
                Assert.Contains("failed rule: criterion count.", diagnostic, StringComparison.Ordinal);
            },
            nextStep => Assert.Equal("Next step: recover <goal> <note>", nextStep));
        Assert.Equal(1, badProvider.Calls);
        scenario.Kernel = await scenario.Repository.LoadAsync();
        var failed = await scenario.Repository.GetOutboxStateAsync(scenario.MessageId);
        Assert.Equal(OrchestratorStateOutboxStatus.Failed, failed!.Status);
        Assert.Equal(string.Join(new string(' ', Environment.NewLine.Length), failureLines), failed.Detail);
        Assert.Null(ReadRow(scenario)![6]); // Released token plus a recent timestamp is not a live lease.
        Assert.NotNull(failed.ProcessingStartedAt);
        Assert.Equal(GoalRefinementReadiness.Failed, Readiness(scenario, failed));
        Assert.True(SpecRefinementFailureResetEvaluation.Evaluate(scenario.Workspace, scenario.Goal));
        SeedAttemptState(scenario, failed.Message.CreatedAt);
        var before = ReadRow(scenario)!;

        var output = await ReviseAsync(scenario, RevisedBrief, joined);

        Assert.Contains("refined-criteria=reset", output, StringComparison.Ordinal);
        Assert.DoesNotContain("refinement is in progress", output, StringComparison.Ordinal);
        var pending = await AssertPendingAsync(scenario, before);
        Assert.Equal(GoalRefinementReadiness.Pending, Readiness(scenario, pending));
        Assert.Null(SpecRefinementLaunchAttemptStore.ForWorkspace(scenario.Workspace).Get(scenario.GoalId));
        Assert.Null(SpecRefinementTransientRetryStore.ForWorkspace(scenario.Workspace).Get(scenario.GoalId));
        Assert.Equal(RevisedBrief, scenario.Goal.AuthoritativeBrief.Text);

        // The readiness gate must permit the retry before calling the executor; direct
        // ProcessAsync alone can claim a failed row and would miss the original defect.
        var goodProvider = new RecordingProvider(GoodResponse);
        var result = await ProcessAsync(scenario, goodProvider);
        Assert.True(result.Claimed);
        Assert.True(result.Attached);
        Assert.Equal(1, goodProvider.Calls);
        Assert.NotNull(goodProvider.Request);
        Assert.Contains(goodProvider.Request.Messages,
            message => message.Content.Contains(RevisedBrief, StringComparison.Ordinal));
        Assert.DoesNotContain(goodProvider.Request.Messages,
            message => message.Content.Contains("Original failure-only sentence.", StringComparison.Ordinal));
        var refined = (await scenario.Repository.LoadAsync()).GetGoal(scenario.GoalId);
        Assert.Equal([RevisedCriterion], refined.RefinedSpec!.AcceptanceCriteria);
        Assert.Equal(GoalRefinementReadiness.Ready,
            GoalRefinementGate.Evaluate(refined, await scenario.Repository.GetOutboxStateAsync(scenario.MessageId), new([])).Readiness);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveLeasePreservesRowAndActiveAttemptAndReportsInProgress(bool joined)
    {
        var scenario = await CreateScenarioAsync();
        // Fixed timestamps sit far from the expiry boundary; execution speed never
        // decides the verdict. These cases exercise the store's existing lease predicate.
        SetClaim(scenario, "2099-01-01T00:00:00.0000000+00:00");
        var processing = await scenario.Repository.GetOutboxStateAsync(scenario.MessageId);
        Assert.Equal(OrchestratorStateOutboxStatus.Processing, processing!.Status);
        SeedAttemptState(scenario, processing.Message.CreatedAt);
        var launchStore = SpecRefinementLaunchAttemptStore.ForWorkspace(scenario.Workspace);
        var retryStore = SpecRefinementTransientRetryStore.ForWorkspace(scenario.Workspace);
        var launch = launchStore.Get(scenario.GoalId);
        var retry = retryStore.Get(scenario.GoalId);
        Assert.NotNull(launch);
        Assert.NotNull(retry);
        Assert.True(SpecRefinementFailureResetEvaluation.Evaluate(scenario.Workspace, scenario.Goal));
        var before = ReadRow(scenario)!;

        var output = await ReviseAsync(scenario, RevisedBrief, joined);

        Assert.Contains("refinement is in progress", output, StringComparison.Ordinal);
        Assert.Equal(before, ReadRow(scenario));
        Assert.Equal(launch, launchStore.Get(scenario.GoalId));
        Assert.Equal(retry, retryStore.Get(scenario.GoalId));
        Assert.Equal(RevisedBrief, scenario.Goal.AuthoritativeBrief.Text);
        Assert.Equal(2, scenario.Goal.AuthoritativeBrief.Version);
        Assert.Equal(OrchestratorStateOutboxStatus.Processing,
            (await scenario.Repository.GetOutboxStateAsync(scenario.MessageId))!.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredLeaseAndQuarantineAreClearedOnRevision(bool joined)
    {
        var scenario = await CreateScenarioAsync();
        SetClaim(scenario, "2000-01-01T00:00:00.0000000+00:00", quarantined: true);
        var before = ReadRow(scenario)!;
        Assert.All(before.Skip(4), value => Assert.NotNull(value));
        SeedAttemptState(scenario, (await scenario.Repository.GetOutboxStateAsync(scenario.MessageId))!.Message.CreatedAt);
        Assert.True(SpecRefinementFailureResetEvaluation.Evaluate(scenario.Workspace, scenario.Goal));

        var output = await ReviseAsync(scenario, RevisedBrief, joined);

        Assert.DoesNotContain("refinement is in progress", output, StringComparison.Ordinal);
        await AssertPendingAsync(scenario, before);
        Assert.Null(SpecRefinementLaunchAttemptStore.ForWorkspace(scenario.Workspace).Get(scenario.GoalId));
        Assert.Null(SpecRefinementTransientRetryStore.ForWorkspace(scenario.Workspace).Get(scenario.GoalId));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NonfailedGoalKeepsExistingRowOrAbsenceAndStoredSpec(bool hasRow, bool joined)
    {
        var scenario = await CreateScenarioAsync(hasRow);
        var spec = new RefinedSpec("Stable contract", [OriginalCriterion], VerificationClass.TestVerifiable, [], [])
        {
            AcceptanceGateOwnedAcceptanceCriteria = [OriginalCriterion],
            CriterionEvidenceDeclarations = [new(OriginalCriterion)]
        };
        scenario.Kernel.SetGoalRefinedSpec(scenario.GoalId, spec);
        await scenario.Repository.SaveAsync(scenario.Kernel);
        Assert.False(SpecRefinementFailureResetEvaluation.Evaluate(scenario.Workspace, scenario.Goal));
        var before = ReadRow(scenario);
        if (hasRow) Assert.NotNull(before);
        else Assert.Null(before);
        const string revisedProse = "Revised prose only.\n\n## Acceptance criteria\n\n1. " + OriginalCriterion;

        var output = await ReviseAsync(scenario, revisedProse, joined);

        Assert.Contains("refined-criteria=unchanged", output, StringComparison.Ordinal);
        Assert.DoesNotContain("refinement is in progress", output, StringComparison.Ordinal);
        Assert.Equal(before, ReadRow(scenario));
        Assert.Equal(hasRow ? 1 : 0,
            (await scenario.Repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind)).Count);
        Assert.Equal(revisedProse, scenario.Goal.AuthoritativeBrief.Text);
        Assert.Equal(spec.BehavioralContract, scenario.Goal.RefinedSpec!.BehavioralContract);
        Assert.Equal(spec.AcceptanceCriteria, scenario.Goal.RefinedSpec.AcceptanceCriteria);
        Assert.Equal(spec.CriterionEvidenceDeclarations, scenario.Goal.RefinedSpec.CriterionEvidenceDeclarations);
        Assert.Single(scenario.Goal.RefinedSpecVersions);
        Assert.Single(scenario.Goal.CriterionEvidenceObligations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedLaunchWithMissingRowInsertsPendingWork(bool joined)
    {
        var scenario = await CreateScenarioAsync(hasRow: false);
        SeedAttemptState(scenario, new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Null(ReadRow(scenario));
        Assert.True(SpecRefinementFailureResetEvaluation.Evaluate(scenario.Workspace, scenario.Goal));

        var output = await ReviseAsync(scenario, RevisedBrief, joined);

        Assert.Contains("refined-criteria=reset", output, StringComparison.Ordinal);
        var pending = await AssertPendingAsync(scenario);
        Assert.Equal(GoalRefinementReadiness.Pending, Readiness(scenario, pending));
        Assert.Null(SpecRefinementLaunchAttemptStore.ForWorkspace(scenario.Workspace).Get(scenario.GoalId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedCriterionBarDiscardsRefinedSpecAndRequeuesRefiner(bool joined)
    {
        const string originalCriterion = "Coverage reaches 40 percent. Developer owns; Acceptance executes. TEST-VERIFIABLE.";
        const string revisedCriterion = "Coverage reaches 60 percent. Developer owns; Acceptance executes. TEST-VERIFIABLE.";
        const string originalBrief = "Original coverage brief.\n\n## Acceptance criteria\n\n1. " + originalCriterion;
        const string revisedBrief = "Require at least 60 percent coverage.\n\n## Acceptance criteria\n\n1. " + revisedCriterion;
        var task = new TaskSpec(TaskId.New(), "Consume the revised specification", AgentRole.Developer);
        var scenario = await CreateScenarioAsync(brief: originalBrief, task: task);
        var initialProvider = new RecordingProvider($$"""
            {
              "behavioralContract": "Require at least 40 percent coverage.",
              "acceptanceCriteria": [{"text":"{{originalCriterion}}","phase":"PreLanding","declared_index":1}],
              "verificationClass": "TestVerifiable",
              "decisions": [
                {"question":"What coverage is needed?","choice":"40 percent","rationale":"Use the initial bar."},
                {"question":"When does the gate pass?","choice":"At 40%","rationale":"Apply the initial bar."}
              ],
              "forks": []
            }
            """);
        Assert.True((await ProcessAsync(scenario, initialProvider)).Attached);
        scenario.Kernel = await scenario.Repository.LoadAsync();
        var initialSpec = scenario.Goal.RefinedSpec;
        Assert.NotNull(initialSpec);
        Assert.Equal("Require at least 40 percent coverage.", initialSpec.BehavioralContract);
        Assert.Equal(["40 percent", "At 40%"], initialSpec.Decisions.Select(decision => decision.Choice));
        Assert.False(SpecRefinementFailureResetEvaluation.Evaluate(scenario.Workspace, scenario.Goal));

        var output = await ReviseAsync(scenario, revisedBrief, joined);

        Assert.Null(scenario.Goal.RefinedSpec);
        Assert.Empty(scenario.Goal.RefinedSpecVersions);
        Assert.Empty(scenario.Goal.CriterionEvidenceObligations);
        Assert.Contains("refined-criteria=reset", output, StringComparison.Ordinal);
        Assert.True(GoalRefinementWorkCoordinator.HasPendingWork(scenario.Goal));
        Assert.Equal(GoalRefinementReadiness.Pending, Readiness(scenario, await AssertPendingAsync(scenario)));
        var segments = scenario.Kernel.BuildTaskBriefSource(scenario.GoalId, task.Id).Segments;
        var workerText = string.Join("\n", segments.SelectMany(segment => segment.Lines));
        Assert.Contains("Coverage reaches 60 percent.", workerText, StringComparison.Ordinal);
        Assert.DoesNotContain("40 percent", workerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("40%", workerText, StringComparison.Ordinal);

        var revisedProvider = new RecordingProvider($$"""
            {
              "behavioralContract": "Enforce the 60 percent coverage bar.",
              "acceptanceCriteria": [{"text":"{{revisedCriterion}}","phase":"PreLanding","declared_index":1}],
              "verificationClass": "TestVerifiable",
              "decisions": [{"question":"What coverage is needed?","choice":"60 percent","rationale":"Use the revised bar."}],
              "forks": []
            }
            """);
        var result = await ProcessAsync(scenario, revisedProvider);
        Assert.True(result.Claimed);
        Assert.True(result.Attached);
        Assert.Equal(1, revisedProvider.Calls);
        Assert.NotNull(revisedProvider.Request);
        Assert.Contains(revisedProvider.Request.Messages,
            message => message.Content.Contains(revisedBrief, StringComparison.Ordinal));
        scenario.Kernel = await scenario.Repository.LoadAsync();
        var revisedSpec = scenario.Goal.RefinedSpec;
        Assert.NotNull(revisedSpec);
        Assert.Equal("Enforce the 60 percent coverage bar.", revisedSpec.BehavioralContract);
        Assert.Equal([revisedCriterion], revisedSpec.AcceptanceCriteria);
        Assert.Equal(new RefinedSpecDecision("What coverage is needed?", "60 percent", "Use the revised bar."),
            Assert.Single(revisedSpec.Decisions));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EvidencedObligationKeepsReDerivedSpecWithoutRequeue(bool joined, bool hasPendingRepair)
    {
        var scenario = await CreateScenarioAsync(hasRow: false);
        const string operatorCriterion = "Operator check";
        const string repairCriterion = "Observe service.";
        const string repairScope = "lifecycle declaration repair required";
        scenario.Kernel.SetGoalRefinedSpec(scenario.GoalId, new RefinedSpec(
            "Old operator check contract.",
            hasPendingRepair ? [operatorCriterion, repairCriterion] : [operatorCriterion],
            VerificationClass.TestVerifiable,
            [new("Who checks the old criterion?", "Operator", "Use the original check.")], [])
        {
            OperatorOwnedAcceptanceCriteria = [operatorCriterion]
        });
        var obligation = Assert.Single(scenario.Goal.CriterionEvidenceObligations);
        scenario.Kernel.RecordCriterionEvidence(scenario.GoalId, obligation.Id, obligation.Owner,
            new string('a', 40), "operator-proof", obligation.RequiredScope, true, "Verified operator check");
        if (hasPendingRepair)
        {
            var snapshot = scenario.Kernel.ExportGoalSnapshot(scenario.GoalId);
            var version = Assert.Single(scenario.Goal.RefinedSpecVersions);
            var repair = new CriterionEvidenceObligation(
                CriterionEvidenceObligation.BuildId(version.Version, 1), 1, version.Version, repairCriterion,
                CriterionEvidenceOwner.Unknown, CriterionEvidenceState.Pending, repairScope,
                "Stored lifecycle declaration repair", version.RecordedAt);
            scenario.Kernel.ReplaceGoalWithSnapshot(snapshot with
            {
                CriterionEvidenceObligations = [.. scenario.Goal.CriterionEvidenceObligations, repair]
            });
        }
        await scenario.Repository.SaveAsync(scenario.Kernel);
        scenario.Kernel = await scenario.Repository.LoadAsync();
        Assert.Contains(scenario.Goal.CriterionEvidenceObligations,
            item => item.Id == obligation.Id && item.ReceiptId is not null);
        if (hasPendingRepair)
        {
            var repair = Assert.Single(scenario.Goal.CriterionEvidenceObligations, item => item.Criterion == repairCriterion);
            Assert.Equal(CriterionEvidenceState.Pending, repair.State);
            Assert.Equal(repairScope, repair.RequiredScope);
        }
        Assert.Equal(hasPendingRepair, SpecRefinementFailureResetEvaluation.Evaluate(scenario.Workspace, scenario.Goal));
        Assert.Null(ReadRow(scenario));

        var output = await ReviseAsync(scenario, RevisedBrief, joined);

        Assert.Contains("refined-criteria=1", output, StringComparison.Ordinal);
        Assert.Equal(RevisedBrief, scenario.Goal.AuthoritativeBrief.Text);
        var spec = scenario.Goal.RefinedSpec;
        Assert.NotNull(spec);
        Assert.Equal("Revised recovery-only sentence.", spec.BehavioralContract);
        Assert.Equal([RevisedCriterion], spec.AcceptanceCriteria);
        Assert.Empty(spec.Decisions);
        Assert.Contains(scenario.Goal.CriterionEvidenceObligations,
            item => item.Id == obligation.Id && item.ReceiptId is not null);
        Assert.False(GoalRefinementWorkCoordinator.HasPendingWork(scenario.Goal));
        Assert.Null(ReadRow(scenario));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UnchangedCriteriaKeepsSpecContractDecisionsAndDoesNotRequeue(bool hasRow, bool joined)
    {
        var scenario = await CreateScenarioAsync(hasRow);
        var originalSpec = new RefinedSpec("Stable contract", [OriginalCriterion], VerificationClass.TestVerifiable,
            [new("Which criterion applies?", OriginalCriterion, "Keep the existing requirement.")], []);
        scenario.Kernel.SetGoalRefinedSpec(scenario.GoalId, originalSpec);
        await scenario.Repository.SaveAsync(scenario.Kernel);
        var before = ReadRow(scenario);
        const string revisedProse = "Revised prose only.\n\n## Acceptance criteria\n\n1. " + OriginalCriterion;

        var output = await ReviseAsync(scenario, revisedProse, joined);

        Assert.Contains("refined-criteria=unchanged", output, StringComparison.Ordinal);
        Assert.Equal(revisedProse, scenario.Goal.AuthoritativeBrief.Text);
        var spec = scenario.Goal.RefinedSpec;
        Assert.NotNull(spec);
        Assert.Equal(originalSpec.BehavioralContract, spec.BehavioralContract);
        Assert.Equal(originalSpec.AcceptanceCriteria, spec.AcceptanceCriteria);
        Assert.Equal(Assert.Single(originalSpec.Decisions), Assert.Single(spec.Decisions));
        Assert.Equal(1, Assert.Single(scenario.Goal.RefinedSpecVersions).BriefVersion);
        Assert.False(GoalRefinementWorkCoordinator.HasPendingWork(scenario.Goal));
        Assert.Equal(before, ReadRow(scenario));
        Assert.Equal(hasRow ? 1 : 0,
            (await scenario.Repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind)).Count);
    }

    private async Task<Scenario> CreateScenarioAsync(bool hasRow = true, string brief = OriginalBrief, TaskSpec? task = null)
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(ModelFunctionPurposes.SpecRefiner, ModelLane.CheapApi,
                new ModelProfile(ProviderName, "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(brief, task is null ? null : [task]);
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        await repository.SaveAsync(kernel);
        if (hasRow) await repository.EnsureOutboxMessageAsync(GoalRefinementWorkCoordinator.CreateMessage(goal.Id));
        return new(workspace, repository, kernel, goal.Id);
    }

    private async Task<string> ReviseAsync(Scenario scenario, string brief, bool joined)
    {
        string output;
        if (joined)
        {
            output = await scenario.Repository.TransactGoalCreationWithOutboxAsync(
                GoalCreationLoadScope.ForGoals([scenario.GoalId], []), (stored, _) =>
                {
                    var result = ExecuteCliAndCaptureResult(["revise", scenario.GoalId.Value, brief], stored, scenario.Workspace);
                    Assert.True(result.Changed);
                    return Task.FromResult((result.Changed, result.Output, (IReadOnlyList<OrchestratorStateOutboxMessage>)[]));
                });
        }
        else
        {
            var result = ExecuteCliAndCaptureResult(["revise", scenario.GoalId.Value, brief], scenario.Kernel, scenario.Workspace);
            Assert.True(result.Changed);
            output = result.Output;
            await scenario.Repository.SaveAsync(scenario.Kernel);
        }
        scenario.Kernel = await scenario.Repository.LoadAsync();
        return output;
    }

    private static Task<GoalRefinementWorkProcessResult> ProcessAsync(Scenario scenario, RecordingProvider provider) =>
        GoalRefinementWorkCoordinator.ProcessAsync(scenario.Repository, scenario.Workspace,
            new InMemoryModelProviderRegistry([provider]), WorkerProfileCatalog.Default(), scenario.GoalId);

    private static GoalRefinementReadiness Readiness(Scenario scenario, OrchestratorStateOutboxState state) =>
        GoalRefinementGate.Evaluate(scenario.Goal, state, new([])).Readiness;

    private static async Task<OrchestratorStateOutboxState> AssertPendingAsync(Scenario scenario, string?[]? before = null)
    {
        var state = await scenario.Repository.GetOutboxStateAsync(scenario.MessageId);
        Assert.NotNull(state);
        Assert.Equal(OrchestratorStateOutboxStatus.Pending, state.Status);
        Assert.Null(state.Detail);
        Assert.Null(state.ProcessingStartedAt);
        var after = ReadRow(scenario);
        Assert.NotNull(after);
        Assert.All(after.Skip(4), value => Assert.Null(value));
        if (before is not null) Assert.Equal(before.Take(4), after.Take(4));
        Assert.Single(await scenario.Repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));
        return state;
    }

    private static void SeedAttemptState(Scenario scenario, DateTimeOffset createdAt)
    {
        var timestamp = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        SpecRefinementLaunchAttemptStore.ForWorkspace(scenario.Workspace).Save(scenario.GoalId,
            new(timestamp, 3, timestamp, scenario.MessageId, scenario.Workspace.SqliteStatePath));
        SpecRefinementTransientRetryStore.ForWorkspace(scenario.Workspace).Save(scenario.GoalId,
            new(scenario.MessageId, createdAt, 3, "SPEC_REFINEMENT_FAILED previous attempt", timestamp));
    }

    private static SqliteConnection OpenConnection(Scenario scenario)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = scenario.Workspace.SqliteStatePath, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static string?[]? ReadRow(Scenario scenario)
    {
        using var connection = OpenConnection(scenario);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, kind, payload_json, created_at, quarantined_at, quarantine_reason,
                   processing_token, processing_started_at FROM state_outbox WHERE id = $id
            """;
        command.Parameters.AddWithValue("$id", scenario.MessageId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var row = Enumerable.Range(0, reader.FieldCount)
            .Select(index => reader.IsDBNull(index) ? null : reader.GetString(index)).ToArray();
        Assert.False(reader.Read());
        return row;
    }

    private static void SetClaim(Scenario scenario, string startedAt, bool quarantined = false)
    {
        using var connection = OpenConnection(scenario);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE state_outbox SET processing_token = 'test-owned-lease', processing_started_at = $started,
                quarantined_at = $quarantined, quarantine_reason = $reason WHERE id = $id
            """;
        command.Parameters.AddWithValue("$started", startedAt);
        command.Parameters.AddWithValue("$quarantined", quarantined ? startedAt : DBNull.Value);
        command.Parameters.AddWithValue("$reason", quarantined ? "SPEC_REFINEMENT_FAILED expired attempt" : DBNull.Value);
        command.Parameters.AddWithValue("$id", scenario.MessageId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private sealed class Scenario(OrchestratorWorkspace workspace, SqliteOrchestratorStateRepository repository,
        AgentOrchestratorKernel kernel, GoalId goalId)
    {
        public OrchestratorWorkspace Workspace { get; } = workspace;
        public SqliteOrchestratorStateRepository Repository { get; } = repository;
        public AgentOrchestratorKernel Kernel { get; set; } = kernel;
        public GoalId GoalId { get; } = goalId;
        public Goal Goal => Kernel.GetGoal(GoalId);
        public string MessageId => GoalRefinementWorkCoordinator.MessageId(GoalId);
    }

    private sealed class RecordingProvider(string response) : IModelProvider
    {
        public string ProviderName => ReviseAfterRefinementFailureTests.ProviderName;
        public int Calls { get; private set; }
        public ModelRequest? Request { get; private set; }
        public Task<ModelResponse> CompleteAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            Request = request;
            return Task.FromResult(new ModelResponse(response, new ModelUsage(1, 1), "stop"));
        }
    }
}
