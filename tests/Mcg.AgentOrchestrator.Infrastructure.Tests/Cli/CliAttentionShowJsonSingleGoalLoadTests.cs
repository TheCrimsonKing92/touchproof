using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class CliAttentionShowJsonSingleGoalLoadTests : CliTaskQueryTestSupport
{
    private const string DeclinePrefix = "global-goal-load-declined:";
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ArchivedGateAndFollowUp_LoadOnceAndMatchFullPayload()
    {
        using var fixture = new Fixture();
        var gate = fixture.CreateGoal("Archived current gate");
        var followUp = fixture.CreateGoal("Archived follow-up with a superseded gate");
        const string question = "Confirm the landed result";
        fixture.Kernel.RequestHumanInputDeduplicated(followUp.Id, null, question,
            kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "operator",
            plannerEvidence: new(0, "follow-up", PostLandingOperatorCheck.Availability,
                "operator", question, "The result is visible after landing", null, null, null));
        fixture.CompleteWithGate(gate, superseded: false);
        fixture.CompleteWithGate(followUp, superseded: true);
        await fixture.Repository.SaveAsync(fixture.Kernel);
        Assert.Equal(2, await fixture.Repository.ArchiveTerminalGoalSnapshotsAsync(Now.AddDays(1), compressSnapshots: true));

        var repository = fixture.OpenQueries();
        Assert.Empty(await repository.ListGateTestObligationGoalIdsAsync());
        var projection = Assert.IsType<AttentionReadProjection>(await repository.ReadAttentionProjectionAsync(
            new AttentionProjectionReadOptions(IncludeGateEvidence: true), CancellationToken.None));
        Assert.Equal(gate.Id.Value, Assert.Single(projection.GateEvidence).GoalId);
        Assert.Equal(followUp.Id.Value, Assert.Single(await repository.ListOpenHumanInputRequestsAsync()).GoalId);
        var archived = (await repository.LoadGoalsAsync([followUp.Id])).GetGoal(followUp.Id);
        Assert.Equal(GoalStatus.Completed, archived.Status);
        Assert.Equal(2, archived.AuthoritativeBrief.Version);
        Assert.Equal(1, Assert.Single(archived.GateTestObligations).BriefVersion);

        var reference = await fixture.RenderFullGlobalShow();
        var queries = new RecordingQueries(repository);
        var (output, phases) = fixture.Execute(queries);

        Assert.Single(phases, phase => phase == "goal-load");
        Assert.DoesNotContain(phases, IsDecline);
        Assert.Equal(new[] { followUp.Id }, Assert.Single(queries.Loads));
        Assert.Equal(Encoding.UTF8.GetBytes(reference), Encoding.UTF8.GetBytes(output));
        using var document = JsonDocument.Parse(output);
        var payload = document.RootElement.GetProperty("payload");
        Assert.Empty(payload.GetProperty("gateEvidence").EnumerateArray());
        Assert.Equal(1, payload.GetProperty("omitted").GetProperty("gateEvidence").GetInt32());
        Assert.Equal(followUp.Id.Value, SingleGoalId(payload, "postLandingFollowUps"));
    }

    [Fact]
    public async Task UnscopedShow_QuietTerminalGateGoals_AreNotLoadedAndPayloadMatchesFullLoad()
    {
        using var fixture = new Fixture();
        var firstArchived = fixture.CreateGoal("First quiet archived gate");
        var secondArchived = fixture.CreateGoal("Second quiet archived gate");
        fixture.CompleteWithGate(firstArchived, superseded: false);
        fixture.CompleteWithGate(secondArchived, superseded: false);

        var waiting = fixture.CreateGoal("Live gate with an open wait");
        fixture.Kernel.ReplaceGoalWithSnapshot(fixture.Kernel.ExportGoalSnapshot(waiting.Id) with
        {
            GateTestObligations = [new("waiting-gate", waiting.AuthoritativeBrief.Version,
                ["WaitingGateTests"], null, "Pending", Now)]
        });
        fixture.Kernel.RequestHumanInput(waiting.Id, null, "Review the result", HumanWaitKind.RiskReview);
        await fixture.Repository.SaveAsync(fixture.Kernel);
        Assert.Equal(2, await fixture.Repository.ArchiveTerminalGoalSnapshotsAsync(Now.AddDays(1), compressSnapshots: true));

        var hot = fixture.CreateGoal("Quiet hot gate");
        await fixture.Repository.SaveGoalSnapshotsAsync([fixture.CompleteWithGate(hot, superseded: false)]);

        var repository = fixture.OpenQueries();
        var projection = Assert.IsType<AttentionReadProjection>(await repository.ReadAttentionProjectionAsync(
            new AttentionProjectionReadOptions(IncludeGateEvidence: true), CancellationToken.None));
        Assert.Equal(new[] { firstArchived.Id.Value, secondArchived.Id.Value, hot.Id.Value, waiting.Id.Value }
                .OrderBy(id => id, StringComparer.Ordinal),
            projection.GateEvidence.Select(row => row.GoalId).OrderBy(id => id, StringComparer.Ordinal));

        var reference = await fixture.RenderFullGlobalShow();
        var queries = new RecordingQueries(repository);
        var (output, phases) = fixture.Execute(queries);

        Assert.Single(phases, phase => phase == "goal-load");
        Assert.DoesNotContain(phases, IsDecline);
        Assert.DoesNotContain("gate-obligation-goal-ids", phases);
        Assert.Equal(0, queries.GateObligationReads);
        Assert.Equal(new[] { waiting.Id }, Assert.Single(queries.Loads));
        Assert.Equal(Encoding.UTF8.GetBytes(reference), Encoding.UTF8.GetBytes(output));
        using var document = JsonDocument.Parse(output);
        var payload = document.RootElement.GetProperty("payload");
        Assert.Equal(waiting.Id.Value, SingleGoalId(payload, "gateEvidence"));
        Assert.Equal(3, payload.GetProperty("omitted").GetProperty("gateEvidence").GetInt32());
    }

    public enum DeclineCase
    {
        OpenWaitsUnsupported,
        ProjectionUnsupported,
        ProjectionUnavailable,
        ParkedRetryFeedback,
        ParkedAttentionRows
    }

    [Theory]
    [InlineData(DeclineCase.OpenWaitsUnsupported, "open-waits-unsupported")]
    [InlineData(DeclineCase.ProjectionUnsupported, "attention-projection-unsupported")]
    [InlineData(DeclineCase.ProjectionUnavailable, "attention-projection-unavailable")]
    [InlineData(DeclineCase.ParkedRetryFeedback, "parked-goal-retry-feedback")]
    [InlineData(DeclineCase.ParkedAttentionRows, "parked-goal-attention-rows")]
    public async Task Decline_RecordsReasonBeforeSingleFullLoad(DeclineCase condition, string reason)
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateGoal("Decline fixture");
        fixture.Complete(fixture.CreateGoal("Quiet goal included only in the full load"));
        if (condition == DeclineCase.ParkedRetryFeedback)
        {
            fixture.Kernel.RetryTaskWithAuthoritativeFeedback(
                goal.Id, Assert.Single(goal.Tasks).Id, "Address the failure.", RetryCause.NewSourceFinding);
        }
        if (condition is DeclineCase.ParkedRetryFeedback or DeclineCase.ParkedAttentionRows)
            fixture.Kernel.ParkGoal(goal.Id, "Exercise parked-goal attention");
        await fixture.Repository.SaveAsync(fixture.Kernel);
        if (condition == DeclineCase.ParkedAttentionRows)
            await fixture.RaiseItem(goal);
        var repository = fixture.OpenQueries();
        var metadata = await repository.ListGoalMetadataAsync();
        var queries = new RecordingQueries(repository, condition);

        var (_, phases) = fixture.Execute(queries);

        Assert.Equal(new[] { DeclinePrefix + reason, "goal-load" },
            phases.Where(phase => IsDecline(phase) || phase == "goal-load"));
        Assert.Equal(metadata.Select(goal => new GoalId(goal.Id)), Assert.Single(queries.Loads));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SnapshotChangesAfterSelection_DoNotReload(bool goalDisappears)
    {
        using var fixture = new Fixture();
        var changed = fixture.CreateGoal("Changes after metadata read");
        var selected = fixture.CreateGoal("Remains selected");
        fixture.Complete(fixture.CreateGoal("Quiet completed goal"));
        await fixture.Repository.SaveAsync(fixture.Kernel);
        var queries = new RecordingQueries(fixture.OpenQueries(), afterLoad: loaded =>
        {
            Assert.Equal(GoalStatus.Active, loaded.GetGoal(changed.Id).Status);
            if (goalDisappears)
            {
                var snapshot = loaded.ExportSnapshot();
                return AgentOrchestratorKernel.FromSnapshot(snapshot with
                {
                    Goals = snapshot.Goals.Where(goal => goal.Id != changed.Id.Value).ToArray()
                });
            }

            loaded.ParkGoal(changed.Id, "Parked since the metadata read");
            return loaded;
        });

        var (_, phases) = fixture.Execute(queries);

        Assert.Single(phases, phase => phase == "goal-load");
        Assert.DoesNotContain(phases, IsDecline);
        Assert.Equal(new[] { changed.Id, selected.Id }.OrderBy(id => id.Value, StringComparer.Ordinal),
            Assert.Single(queries.Loads).OrderBy(id => id.Value, StringComparer.Ordinal));
    }

    [Fact]
    public async Task BoundedSelection_ExcludesQuietCompletedGoalsWithOrWithoutSupersededGates()
    {
        using var fixture = new Fixture();
        fixture.Complete(fixture.CreateGoal("Quiet archived goal"));
        fixture.CompleteWithGate(fixture.CreateGoal("Quiet archived superseded gate"), superseded: true);
        var currentGate = fixture.CreateGoal("Archived current gate");
        fixture.CompleteWithGate(currentGate, superseded: false);

        var duty = fixture.CreateGoal("Completed goal with post-landing duty");
        const string criterion = "Check the landed configuration";
        fixture.Kernel.SetGoalRefinedSpec(duty.Id, new RefinedSpec(
            "Preserve the landed configuration", [criterion], VerificationClass.RealWorldDependent, [], [])
        {
            OperatorOwnedAcceptanceCriteria = [criterion],
            CriterionEvidenceDeclarations =
            [
                new(criterion, CriterionEvidencePhase.PostLanding,
                    new(CriterionObservationKind.RepositoryState, "Configuration is present", "settings.json"), Atomic: true)
            ]
        });
        fixture.Complete(duty);
        Assert.Single(fixture.Kernel.GetGoal(duty.Id).OutstandingPostLandingDuties);
        var waiting = fixture.CreateGoal("Live goal with a wait");
        fixture.Kernel.RequestHumanInput(waiting.Id, null, "Review the result", HumanWaitKind.RiskReview);
        var item = fixture.CreateGoal("Live goal with an open item");
        await fixture.RaiseItem(item);
        var ownerQuestion = fixture.CreateGoal("Parked goal with an owner question");
        fixture.Kernel.ParkGoal(ownerQuestion.Id, "Await owner direction");
        fixture.Kernel.ReplaceGoalWithSnapshot(fixture.Kernel.ExportGoalSnapshot(ownerQuestion.Id) with
        {
            CurrentHold = new("fixture-hold", "author-owner-question",
                "author-owner-question item=HumanInput:fixture-wait reason=owner question=Choose? recommendation=Yes", Now)
        });
        var live = fixture.CreateGoal("Live goal with no attention rows");
        await fixture.Repository.SaveAsync(fixture.Kernel);
        Assert.Equal(4, await fixture.Repository.ArchiveTerminalGoalSnapshotsAsync(Now.AddDays(1), compressSnapshots: true));

        var quietHot = fixture.Complete(fixture.CreateGoal("Quiet hot goal"));
        var historicalHot = fixture.CompleteWithGate(fixture.CreateGoal("Quiet hot superseded gate"), superseded: true);
        await fixture.Repository.SaveGoalSnapshotsAsync([quietHot, historicalHot]);

        var repository = fixture.OpenQueries();
        Assert.Equal(historicalHot.Id, Assert.Single(await repository.ListGateTestObligationGoalIdsAsync()).Value);
        var queries = new RecordingQueries(repository);
        var (_, phases) = fixture.Execute(queries);

        Assert.Single(phases, phase => phase == "goal-load");
        Assert.DoesNotContain(phases, IsDecline);
        GoalId[] expected = [duty.Id, waiting.Id, item.Id, ownerQuestion.Id, live.Id];
        Assert.Equal(expected.OrderBy(id => id.Value, StringComparer.Ordinal),
            Assert.Single(queries.Loads).OrderBy(id => id.Value, StringComparer.Ordinal));
    }

    private static bool IsDecline(string phase) => phase.StartsWith(DeclinePrefix, StringComparison.Ordinal);

    private static string? SingleGoalId(JsonElement payload, string field) =>
        Assert.Single(payload.GetProperty(field).EnumerateArray()).GetProperty("goalId").GetString();

    private sealed class FixedTime : TimeProvider, IClock
    {
        public DateTimeOffset UtcNow => Now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = CreateTempDirectory();
        private readonly FixedTime _time = new();

        public Fixture()
        {
            Workspace = OrchestratorWorkspace.ForDirectory(_root);
            StateDbMigrations.EnsureUpToDate(Workspace.SqliteStatePath);
            Repository = new SqliteOrchestratorStateRepository(Workspace.SqliteStatePath);
            Store = CollaborationItemStore.ForDirectory(Workspace.OrchestratorDirectory);
            Kernel = new AgentOrchestratorKernel(_time);
        }

        public OrchestratorWorkspace Workspace { get; }
        public SqliteOrchestratorStateRepository Repository { get; }
        public CollaborationItemStore Store { get; }
        public AgentOrchestratorKernel Kernel { get; }

        public SqliteOrchestratorStateRepository OpenQueries() =>
            SqliteOrchestratorStateRepository.OpenReadOnly(Workspace.SqliteStatePath);

        public Goal CreateGoal(string objective)
        {
            var goal = Kernel.CreateGoal(GoalId.New(), objective,
                [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
            Kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            return goal;
        }

        public Task<CollaborationItem> RaiseItem(Goal goal) =>
            Store.RaiseAsync(CollaborationItemType.Decision, goal.Id.Value,
                "Choose the next action", "Proceed with the current plan?", $"decision:{goal.Id.Value}");

        public GoalSnapshot Complete(Goal goal)
        {
            var before = Kernel.ExportGoalSnapshot(goal.Id);
            var completed = before with
            {
                Status = GoalStatus.Completed,
                TerminatedAt = Now,
                Tasks = before.Tasks.Select(task => task with { Status = WorkTaskStatus.Completed }).ToArray()
            };
            Kernel.ReplaceGoalWithSnapshot(completed);
            return completed;
        }

        public GoalSnapshot CompleteWithGate(Goal goal, bool superseded)
        {
            var snapshot = Complete(goal) with
            {
                GateTestObligations = [new("gate-" + goal.Id.Value, 1, ["RequiredGateTests"], null, "Pending", Now)]
            };
            if (superseded)
            {
                var revisedBrief = new GoalBriefVersion(2, "Revised brief", Now);
                snapshot = snapshot with
                {
                    Objective = revisedBrief.Text,
                    BriefVersions =
                    [
                        goal.AuthoritativeBrief with { SupersededByVersion = revisedBrief.Version },
                        revisedBrief
                    ]
                };
            }

            Kernel.ReplaceGoalWithSnapshot(snapshot);
            return snapshot;
        }

        public (string Output, string[] Phases) Execute(RecordingQueries queries)
        {
            using var invocation = CliInvocationPhases.Begin(() => 0);
            var output = CaptureConsole(() => CliAttentionShowJsonQueryCommand.Execute(
                ["attention", "show", "--json"], queries, Workspace, _time, Store));
            return (output, invocation.Snapshot().Select(phase => phase.Name).ToArray());
        }

        public async Task<string> RenderFullGlobalShow()
        {
            var repository = OpenQueries();
            var metadata = await repository.ListGoalMetadataAsync();
            var kernel = await repository.LoadGoalsAsync(metadata.Select(goal => new GoalId(goal.Id)).ToArray());
            var waits = CliCommandHandlers.HumanWaitsForAttention(kernel, null, includeHistory: false);
            var items = CliCommandHandlers.CollaborationItemsForAttention(
                await Store.GetAttentionQueueAsync(), kernel, null, includeHistory: false);
            var identityUniverse = (await Store.ListAsync()).Where(CliCommandHandlers.IsSpecClarification).ToArray();
            var decisions = await OwnerDecisionReader.ReadAsync(OwnerQuestionReadModelFactory.ForWorkspace(Workspace));
            return AttentionShowAgentReadView.Render(null, waits, items,
                item => CliCommandHandlers.IsSpecClarification(item)
                    ? CliCommandHandlers.ClarificationId(item, identityUniverse) : null,
                _time, kernel.Goals, decisions, PlannerBriefAmendmentHoldAttentionView.Holds(kernel, kernel.Goals))
                + Environment.NewLine;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private sealed class RecordingQueries(IOrchestratorStateQueries inner, DeclineCase? condition = null,
        Func<AgentOrchestratorKernel, AgentOrchestratorKernel>? afterLoad = null) : IOrchestratorStateQueries
    {
        public List<GoalId[]> Loads { get; } = [];
        public int GateObligationReads { get; private set; }

        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default) =>
            inner.ListGoalMetadataAsync(cancellationToken);

        public Task<IReadOnlyList<HumanInputRequestSnapshot>> ListOpenHumanInputRequestsAsync(
            CancellationToken cancellationToken = default) => condition == DeclineCase.OpenWaitsUnsupported
                ? throw new NotSupportedException()
                : inner.ListOpenHumanInputRequestsAsync(cancellationToken);

        public Task<IReadOnlyList<GoalId>> ListGateTestObligationGoalIdsAsync(
            IReadOnlyCollection<GoalId>? goalIds = null, CancellationToken cancellationToken = default)
        {
            GateObligationReads++;
            return inner.ListGateTestObligationGoalIdsAsync(goalIds, cancellationToken);
        }

        public Task<AttentionReadProjection?> ReadAttentionProjectionAsync(AttentionProjectionReadOptions options,
            CancellationToken cancellationToken) => condition switch
            {
                DeclineCase.ProjectionUnsupported => throw new NotSupportedException(),
                DeclineCase.ProjectionUnavailable => Task.FromResult<AttentionReadProjection?>(null),
                _ => inner.ReadAttentionProjectionAsync(options, cancellationToken)
            };

        public async Task<AgentOrchestratorKernel> LoadGoalsAsync(IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default)
        {
            Loads.Add(goalIds.ToArray());
            var loaded = await inner.LoadGoalsAsync(goalIds, cancellationToken);
            return afterLoad?.Invoke(loaded) ?? loaded;
        }
    }
}
