using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel safe: lifecycle/store fixtures are private; the class fixture retains build-root isolation.
public sealed class CliAttentionPostLandingDutyReadTests : Xunit.IClassFixture<IsolatedDotnetRootFixture>
{
    private const string Unrelated = "ffffffffaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Parked = "fffffffeaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task GlobalJsonShow_ManyTerminalGoals_LoadsSelectedGoalsAndMatchesFullLoadPayload()
    {
        using var fixture = await PostLandingObligationTests.Fixture.Create();
        await fixture.Land();
        var kernel = fixture.Kernel;
        var now = fixture.At.AddHours(1);
        var renderTime = new FixedRenderTime(now);
        var agents = AgentCatalog.Default().Agents;

        const int terminalCount = 64;
        for (var index = 1; index <= terminalCount; index++)
        {
            var terminal = kernel.CreateGoal(new GoalId($"{index:x8}aaaaaaaaaaaaaaaaaaaaaaaa"), "Quiet terminal goal");
            kernel.ReplaceGoalWithSnapshot(CompletedSnapshot(terminal));
        }

        var archivedGate = kernel.CreateGoal(new GoalId("aaaaaaaa111111111111111111111111"), "Archived gate goal");
        kernel.ReplaceGoalWithSnapshot(CompletedSnapshot(archivedGate) with { GateTestObligations = [Obligation(archivedGate)] });

        var waiting = kernel.CreateGoal(new GoalId("bbbbbbbb111111111111111111111111"), "Waiting goal");
        kernel.ActivateGoal(waiting.Id, agents);
        kernel.RequestHumanInput(waiting.Id, null, "Review the fixture goal", HumanWaitKind.RiskReview);

        var itemGoal = kernel.CreateGoal(new GoalId("cccccccc111111111111111111111111"), "Queue item goal");
        kernel.ActivateGoal(itemGoal.Id, agents);
        var store = CollaborationItemStore.ForDirectory(fixture.Workspace.OrchestratorDirectory);
        await store.RaiseAsync(CollaborationItemType.Clarification, itemGoal.Id.Value,
            "Confirm fixture behavior", "Which output should be retained?", $"spec-clarification:{itemGoal.Id.Value}:read-contract");

        var feedbackTask = new TaskSpec(TaskId.New(), "Retry the failed task", AgentRole.Developer);
        var feedbackGoal = kernel.CreateGoal(new GoalId(Unrelated), "Goal with retry feedback only", [feedbackTask]);
        kernel.ActivateGoal(feedbackGoal.Id, agents);
        var feedbackSnapshot = kernel.ExportGoalSnapshot(feedbackGoal.Id);
        kernel.ReplaceGoalWithSnapshot(feedbackSnapshot with
        {
            Status = GoalStatus.Failed,
            Tasks = [Assert.Single(feedbackSnapshot.Tasks) with
                { Status = WorkTaskStatus.Failed, AcceptedRetryFeedback = new("Cover the earlier failure.", now) }]
        });

        var ownerQuestion = kernel.CreateGoal(new GoalId("dddddddd111111111111111111111111"), "Owner question goal");
        kernel.ActivateGoal(ownerQuestion.Id, agents);
        kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(ownerQuestion.Id) with
        {
            CurrentHold = new("fixture-hold", "author-owner-question",
                "author-owner-question item=HumanInput:fixture-wait reason=owner question=Choose? recommendation=Yes", now)
        });

        var followUp = kernel.CreateGoal(new GoalId("eeeeeeee111111111111111111111111"), "Landed follow-up goal");
        kernel.ActivateGoal(followUp.Id, agents);
        const string followUpQuestion = "Confirm the landed result";
        kernel.RequestHumanInputDeduplicated(followUp.Id, null, followUpQuestion,
            kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "operator",
            plannerEvidence: new(0, "follow-up", PostLandingOperatorCheck.Availability,
                "operator", followUpQuestion, "The result is visible after landing", null, null, null));
        kernel.ReplaceGoalWithSnapshot(CompletedSnapshot(followUp));

        kernel.CreateGoal(new GoalId(Parked), "Quiet parked goal",
            [new TaskSpec(TaskId.New(), "Pending work without retry feedback", AgentRole.Developer)]);
        kernel.ParkGoal(new GoalId(Parked), "No open attention rows");
        await fixture.Repository.SaveAsync(kernel);
        var archived = await fixture.Repository.ArchiveTerminalGoalSnapshotsAsync(now.AddDays(1), compressSnapshots: true);
        Assert.True(archived > terminalCount);

        // Save the two hot obligations in reverse ID order so rowid ordering would change the payload.
        var laterHotGate = await SaveHotGate("99999999111111111111111111111111");
        var earlierHotGate = await SaveHotGate("88888888111111111111111111111111");
        var reads = new List<GoalSnapshotReadObservation>();
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath, reads.Add);
        Assert.Equal(new[] { laterHotGate, earlierHotGate }, await repository.ListGateTestObligationGoalIdsAsync());
        var reference = await RenderFullGlobalShow(fixture, store, renderTime);
        var queries = new CountingQueries(repository);

        var output = AsyncLocalConsoleRouter.Capture(() => CliAttentionShowJsonQueryCommand.Execute(
            ["attention", "show", "--json"], queries, fixture.Workspace, renderTime, store));

        GoalId[] expectedIds = [fixture.Goal.Id, archivedGate.Id, waiting.Id, itemGoal.Id, feedbackGoal.Id,
            ownerQuestion.Id, followUp.Id, laterHotGate, earlierHotGate];
        Assert.Equal(expectedIds.OrderBy(id => id.Value, StringComparer.Ordinal),
            Assert.Single(queries.LoadCalls).OrderBy(id => id.Value, StringComparer.Ordinal));
        Assert.Equal(reference, output);
        Assert.Contains(reads, read => read.Operation == "attention-archive-decode" && read.GoalId == archivedGate.Id.Value);
        Assert.True(reads.Count(read => read.Operation == "attention-archive-decode") < archived);

        using var document = JsonDocument.Parse(output);
        var payload = document.RootElement.GetProperty("payload");
        foreach (var field in new[] { "waits", "items", "ownerQuestionHolds",
            "postLandingDuties", "postLandingFollowUps", "retryFeedbackDelivery" })
            Assert.NotEmpty(payload.GetProperty(field).EnumerateArray());
        Assert.Empty(payload.GetProperty("gateEvidence").EnumerateArray());
        Assert.Equal(3, payload.GetProperty("omitted").GetProperty("gateEvidence").GetInt32());

        GoalSnapshot CompletedSnapshot(Goal goal)
        {
            var snapshot = kernel.ExportGoalSnapshot(goal.Id);
            return snapshot with
            {
                Status = GoalStatus.Completed,
                TerminatedAt = now,
                Tasks = snapshot.Tasks.Select(task => task with { Status = WorkTaskStatus.Completed }).ToArray()
            };
        }

        GateTestObligation Obligation(Goal goal) =>
            new("gate-" + goal.Id.Value, goal.AuthoritativeBrief.Version, ["RequiredGateTests"], null, "Pending", now);

        async Task<GoalId> SaveHotGate(string id)
        {
            var goal = kernel.CreateGoal(new GoalId(id), "Hot terminal gate goal");
            await fixture.Repository.SaveGoalSnapshotsAsync(
                [CompletedSnapshot(goal) with { GateTestObligations = [Obligation(goal)] }]);
            return goal.Id;
        }
    }

    [Fact]
    public async Task GlobalJsonShow_ParkedGoalWithRetryFeedback_FallsBackToFullLoad()
    {
        using var fixture = await CreateLandedFixture(archive: true);
        var task = new TaskSpec(TaskId.New(), "Retry before parking", AgentRole.Developer);
        var goal = fixture.Kernel.CreateGoal(new GoalId("eeeeeeeeaaaaaaaaaaaaaaaaaaaaaaaa"),
            "Parked goal with retry feedback", [task]);
        fixture.Kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        const string feedback = "Cover the earlier failure.";
        var retried = fixture.Kernel.RetryTaskWithAuthoritativeFeedback(goal.Id, task.Id, feedback, RetryCause.NewSourceFinding);
        Assert.Equal(feedback, retried.AcceptedRetryFeedback?.Message);
        Assert.Equal(GoalStatus.Parked, fixture.Kernel.ParkGoal(goal.Id, "Defer the retry").Status);
        await fixture.Repository.SaveAsync(fixture.Kernel);

        var store = CollaborationItemStore.OpenExisting(fixture.Workspace.OrchestratorDirectory);
        var time = new FixedRenderTime(fixture.At.AddHours(1));
        var reference = await RenderFullGlobalShow(fixture, store, time);
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath);
        var metadata = await repository.ListGoalMetadataAsync();
        var queries = new CountingQueries(repository);

        var output = AsyncLocalConsoleRouter.Capture(() => CliAttentionShowJsonQueryCommand.Execute(
            ["attention", "show", "--json"], queries, fixture.Workspace, time, store));

        Assert.Equal(metadata.Select(summary => new GoalId(summary.Id)), Assert.Single(queries.LoadCalls));
        Assert.Equal(reference, output);
        using var document = JsonDocument.Parse(output);
        var row = Assert.Single(document.RootElement.GetProperty("payload").GetProperty("retryFeedbackDelivery").EnumerateArray());
        Assert.Equal(goal.Id.Value, row.GetProperty("goalId").GetString());
        Assert.Equal(task.Id.Value, row.GetProperty("taskId").GetString());
    }

    [Fact]
    public async Task GlobalJsonShow_UnsupportedGateObligationQuery_FallsBackToFullLoad()
    {
        using var fixture = await CreateLandedFixture(archive: true);
        var store = CollaborationItemStore.OpenExisting(fixture.Workspace.OrchestratorDirectory);
        var time = new FixedRenderTime(fixture.At.AddHours(1));
        var reference = await RenderFullGlobalShow(fixture, store, time);
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath);
        var metadata = await repository.ListGoalMetadataAsync();
        var queries = new CountingQueries(repository, supportsGateObligations: false);

        var output = AsyncLocalConsoleRouter.Capture(() => CliAttentionShowJsonQueryCommand.Execute(
            ["attention", "show", "--json"], queries, fixture.Workspace, time, store));

        Assert.Equal(1, queries.GateObligationReads);
        Assert.Equal(metadata.Select(goal => new GoalId(goal.Id)), Assert.Single(queries.LoadCalls));
        Assert.Equal(reference, output);
    }

    private static async Task<string> RenderFullGlobalShow(PostLandingObligationTests.Fixture fixture,
        ICollaborationItemStore store, TimeProvider time)
    {
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath);
        var metadata = await repository.ListGoalMetadataAsync();
        var kernel = await repository.LoadGoalsAsync(metadata.Select(goal => new GoalId(goal.Id)).ToArray());
        var waits = CliCommandHandlers.HumanWaitsForAttention(kernel, null, includeHistory: false);
        var items = CliCommandHandlers.CollaborationItemsForAttention(
            await store.GetAttentionQueueAsync(), kernel, null, includeHistory: false);
        var identityUniverse = (await store.ListAsync()).Where(CliCommandHandlers.IsSpecClarification).ToArray();
        var decisions = await OwnerDecisionReader.ReadAsync(OwnerQuestionReadModelFactory.ForWorkspace(fixture.Workspace));
        return AttentionShowAgentReadView.Render(null, waits, items,
            item => CliCommandHandlers.IsSpecClarification(item)
                ? CliCommandHandlers.ClarificationId(item, identityUniverse) : null, time, kernel.Goals, decisions,
            PlannerBriefAmendmentHoldAttentionView.Holds(kernel, kernel.Goals)) + Environment.NewLine;
    }

    private sealed class FixedRenderTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Theory]
    [InlineData("bare", false)]
    [InlineData("list", false)]
    [InlineData("summary", true)]
    [InlineData("summary-reversed", false)]
    [InlineData("show", true)]
    [InlineData("show-positional", false)]
    [InlineData("show-option", false)]
    public async Task JsonRoutes_AppendPopulatedDutiesWithOriginalAuthority(string form, bool archive)
    {
        using var fixture = await CreateLandedFixture(archive);
        var duty = Assert.Single(fixture.Goal.OutstandingPostLandingDuties);
        var queries = new CountingQueries(SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath));
        var args = JsonArgs(form, fixture.Goal.Id.Value);

        var output = AsyncLocalConsoleRouter.Capture(() =>
        {
            if (form.StartsWith("show", StringComparison.Ordinal))
                CliAttentionShowJsonQueryCommand.Execute(args, queries, fixture.Workspace);
            else
                CliAttentionJsonQueryCommand.Execute(args, queries, fixture.Workspace);
        });

        using var document = JsonDocument.Parse(output);
        var envelope = document.RootElement;
        Assert.Equal(1, envelope.GetProperty("schemaVersion").GetInt32());
        var payload = envelope.GetProperty("payload");
        string[] legacyFields = form.StartsWith("show", StringComparison.Ordinal)
            ? ["goalId", "waits", "gateEvidence", "items", "ownerQuestionHolds"]
            : form.StartsWith("summary", StringComparison.Ordinal)
                ? ["waits", "items", "providerHolds", "ownerQuestionHolds"]
                : ["waits", "gateEvidence", "items", "providerHolds", "ownerQuestionHolds"];
        if (form == "show") legacyFields = [.. legacyFields, "decisions", "hiddenByReason"];
        var addedFields = form.StartsWith("show", StringComparison.Ordinal)
            ? new[] { "postLandingDuties" } : ["postLandingDuties", "unlinkedGoals"];
        Assert.Equal(legacyFields.Concat(addedFields),
            payload.EnumerateObject().Select(property => property.Name));
        var row = Assert.Single(payload.GetProperty("postLandingDuties").EnumerateArray());
        Assert.Equal(fixture.Goal.Id.Value, row.GetProperty("goalId").GetString());
        Assert.Equal(duty.Id, row.GetProperty("obligationId").GetString());
        Assert.Equal(duty.CriterionVersion, row.GetProperty("criterionVersion").GetInt32());
        Assert.Equal("PostLanding", row.GetProperty("phase").GetString());
        Assert.Equal("Pending", row.GetProperty("state").GetString());
        Assert.Equal("Operator", row.GetProperty("owner").GetString());
        Assert.Equal(fixture.Candidate, row.GetProperty("originalArtifact").GetString());
        Assert.Equal(duty.Publication!.PromotedMainRevision,
            row.GetProperty("publication").GetProperty("promotedMainRevision").GetString());
        Assert.Equal(duty.ObservationScope!.Target,
            row.GetProperty("observationScope").GetProperty("target").GetString());
        Assert.Equal(duty.ObservationScope.Condition,
            row.GetProperty("observationScope").GetProperty("condition").GetString());
        Assert.Contains("criterion-evidence-record --goal " + fixture.Goal.Id.Value,
            row.GetProperty("nextAction").GetString());
        Assert.Contains(duty.Id, row.GetProperty("nextAction").GetString());
        if (form.StartsWith("summary", StringComparison.Ordinal))
            Assert.Equal("gateEvidence", Assert.Single(envelope.GetProperty("omittedSections").EnumerateArray()).GetString());
        if (!form.StartsWith("show", StringComparison.Ordinal))
            Assert.Empty(queries.LoadCalls); // Duty projection must not hydrate unrelated goals.
        await AssertStillPending(fixture, duty.Id);
    }

    [Theory]
    [InlineData("attention", false)]
    [InlineData("attention list", false)]
    [InlineData("attention show", true)]
    [InlineData("attention show positional", false)]
    [InlineData("attention show --goal selected", true)]
    public async Task TextRoutes_LoadOnlyDutyOwnerIncludingArchivedCompletedGoal(string command, bool archive)
    {
        using var fixture = await CreateLandedFixture(archive);
        var duty = Assert.Single(fixture.Goal.OutstandingPostLandingDuties);
        var queries = new CountingQueries(SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath));
        var args = command.Replace("positional", fixture.Goal.Id.Value, StringComparison.Ordinal)
            .Replace("selected", fixture.Goal.Id.Value, StringComparison.Ordinal).Split(' ');
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        var served = false;

        var output = AsyncLocalConsoleRouter.Capture(() => served = CliAttentionQueryCommand.TryExecute(args, queries,
            fixture.Workspace, new InMemoryModelProviderRegistry([]),
            ref agents, ref profiles, ref currentGoal));

        Assert.True(served);
        Assert.Equal(new[] { fixture.Goal.Id }, Assert.Single(queries.LoadCalls));
        Assert.Contains("phase=PostLanding state=Pending owner=Operator", output);
        Assert.Contains(duty.Id, output);
        Assert.Contains("artifact=" + fixture.Candidate, output);
        Assert.Contains("target=" + duty.ObservationScope!.Target, output);
        Assert.Contains("criterion-evidence-record --goal " + fixture.Goal.Id.Value, output);
        Assert.DoesNotContain(Unrelated, output);
        Assert.DoesNotContain(Parked, output);
        await AssertStillPending(fixture, duty.Id);
    }

    [Theory]
    [InlineData("attention")]
    [InlineData("attention list")]
    [InlineData("attention show")]
    public async Task TextRoutes_UnsupportedProjection_DiscoversArchivedDuty(string command)
    {
        using var fixture = await CreateLandedFixture(archive: true);
        var duty = Assert.Single(fixture.Goal.OutstandingPostLandingDuties);
        var queries = new CountingQueries(
            SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath), supportsProjection: false);
        var args = command.Split(' ');
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        var providers = new InMemoryModelProviderRegistry([]);

        var output = AsyncLocalConsoleRouter.Capture(() => Assert.True(
            CliAttentionQueryCommand.TryExecute(args, queries, fixture.Workspace, providers,
                ref agents, ref profiles, ref currentGoal)));

        Assert.Equal(2, queries.LoadCalls.Count);
        Assert.Equal(new[] { fixture.Goal.Id, new GoalId(Unrelated), new GoalId(Parked) }.OrderBy(id => id.Value),
            queries.LoadCalls[0].OrderBy(id => id.Value));
        Assert.Equal(new[] { fixture.Goal.Id }, queries.LoadCalls[1]);
        Assert.Contains(duty.Id, output);
        Assert.Contains("phase=PostLanding state=Pending owner=Operator", output);
        Assert.Contains("artifact=" + fixture.Candidate, output);
        await AssertStillPending(fixture, duty.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedJsonShow_UnrelatedGoalRetainsLegacyFieldSet(bool option)
    {
        using var fixture = await CreateLandedFixture(archive: false);
        var queries = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath);
        string[] args = option
            ? ["attention", "show", "--goal", "FFFFFFFF", "--json"]
            : ["attention", "show", "FFFFFFFF", "--json"];

        var output = AsyncLocalConsoleRouter.Capture(() => CliAttentionShowJsonQueryCommand.Execute(args, queries, fixture.Workspace));

        using var document = JsonDocument.Parse(output);
        var payload = document.RootElement.GetProperty("payload");
        Assert.Equal(Unrelated, payload.GetProperty("goalId").GetString());
        Assert.Equal(new[] { "goalId", "waits", "gateEvidence", "items", "ownerQuestionHolds" },
            payload.EnumerateObject().Select(property => property.Name));
        Assert.DoesNotContain("postLandingDuties", output);
        Assert.DoesNotContain(Assert.Single(fixture.Goal.OutstandingPostLandingDuties).Id, output);
    }

    [Theory]
    [InlineData("attention")]
    [InlineData("attention list")]
    [InlineData("attention show")]
    public async Task TextRoutes_ReadProjectionWithoutGateEvidence(string command)
    {
        using var fixture = await CreateLandedFixture(archive: false);
        var queries = new ProjectionRecordingQueries(
            SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath));

        CaptureTextRoute(command, queries, fixture.Workspace);

        Assert.False(Assert.Single(queries.ProjectionOptions).IncludeGateEvidence);
    }

    [Theory]
    [InlineData("attention")]
    [InlineData("attention list")]
    [InlineData("attention show")]
    public async Task TextRoutes_ArchivedGateGoals_SkipArchiveReadsAndMatchGateEnabledOutput(string command)
    {
        const int archiveCount = 100;
        const string archivePayloadSelect = "SELECT snapshot_json FROM goal_snapshot_archive WHERE goal_id = $id";
        const string activeSelector = "ActiveGoalRequiredTests";
        const string waitQuestion = "Review the fixture goal";
        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
            _ = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);

            var clock = new ArchiveFixtureClock();
            var kernel = new AgentOrchestratorKernel(clock);
            var archivedIds = new List<string>();
            for (var index = 1; index <= archiveCount; index++)
            {
                var goal = kernel.CreateGoal(new GoalId($"{index:x8}aaaaaaaaaaaaaaaaaaaaaaaa"), "Archived goal");
                archivedIds.Add(goal.Id.Value);
                var snapshot = kernel.ExportGoalSnapshot(goal.Id);
                kernel.ReplaceGoalWithSnapshot(snapshot with
                {
                    Status = GoalStatus.Completed,
                    TerminatedAt = clock.UtcNow,
                    Tasks = snapshot.Tasks.Select(task => task with { Status = WorkTaskStatus.Completed }).ToArray(),
                    GateTestObligations = [new("gate-" + goal.Id.Value, goal.AuthoritativeBrief.Version,
                        ["ArchivedGoalRequiredTests"], null, "Pending", clock.UtcNow)]
                });
            }

            var gateGoal = kernel.CreateGoal(new GoalId("aaaaaaaa111111111111111111111111"), "Active gate goal");
            var waitingGoal = kernel.CreateGoal(new GoalId("bbbbbbbb111111111111111111111111"), "Waiting goal");
            var unrelatedGoal = kernel.CreateGoal(new GoalId(Unrelated), "Unrelated live goal");
            var agents = AgentCatalog.Default().Agents;
            foreach (var goal in new[] { gateGoal, waitingGoal, unrelatedGoal })
                kernel.ActivateGoal(goal.Id, agents);
            kernel.RequestHumanInput(waitingGoal.Id, null, waitQuestion, HumanWaitKind.RiskReview);
            kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(gateGoal.Id) with
            {
                GateTestObligations = [new("gate-" + gateGoal.Id.Value, gateGoal.AuthoritativeBrief.Version,
                    [activeSelector], null, "Pending", clock.UtcNow)]
            });
            await repository.SaveAsync(kernel);
            Assert.Equal(archiveCount, await repository.ArchiveTerminalGoalSnapshotsAsync(
                clock.UtcNow.AddDays(1), compressSnapshots: true));

            var statements = new List<string>();
            var reads = new List<GoalSnapshotReadObservation>();
            ProjectionRecordingQueries OpenQueries(bool forceGateEvidence = false) =>
                new(new SqliteOrchestratorStateRepository(workspace.SqliteStatePath, statements.Add,
                    telemetryOptions: null, readObserver: reads.Add), forceGateEvidence);

            var reference = OpenQueries(forceGateEvidence: true);
            var referenceOutput = CaptureTextRoute(command, reference, workspace);
            Assert.Equal(archiveCount, statements.Count(statement => statement == archivePayloadSelect));
            Assert.Equal(archivedIds, reads.Where(read => read.Operation == "attention-archive-decode")
                .Select(read => read.GoalId).OrderBy(id => id, StringComparer.Ordinal));

            statements.Clear();
            reads.Clear();
            var optimized = OpenQueries();
            var output = CaptureTextRoute(command, optimized, workspace);

            Assert.DoesNotContain(statements, statement => statement == archivePayloadSelect);
            Assert.DoesNotContain(reads, read => read.Operation == "attention-archive-decode");
            Assert.Equal(referenceOutput, output);
            Assert.Equal(Assert.Single(reference.LoadCalls), Assert.Single(optimized.LoadCalls));
            Assert.Equal(reference.LoadedGoalIds, optimized.LoadedGoalIds);
            Assert.Contains(waitQuestion, output);

            var show = command == "attention show";
            GoalId[] expectedIds = show ? [gateGoal.Id, waitingGoal.Id] : [waitingGoal.Id];
            Assert.Equal(expectedIds, optimized.LoadedGoalIds.OrderBy(id => id.Value, StringComparer.Ordinal));
            if (show)
            {
                Assert.Contains(
                    $"Gate evidence: identity=null goal={gateGoal.Id} owner=acceptance-gate availability=post-implementation next=Acceptance executes [{activeSelector}]",
                    output);
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static string CaptureTextRoute(string command, IOrchestratorStateQueries queries, OrchestratorWorkspace workspace)
    {
        var args = command.Split(' ');
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        var providers = new InMemoryModelProviderRegistry([]);
        return AsyncLocalConsoleRouter.Capture(() => Assert.True(
            CliAttentionQueryCommand.TryExecute(args, queries, workspace, providers,
                ref agents, ref profiles, ref currentGoal)));
    }

    private sealed class ArchiveFixtureClock : IClock
    {
        // The text renderer clamps future wait ages to zero, keeping the full output deterministic.
        public DateTimeOffset UtcNow => new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class ProjectionRecordingQueries(IOrchestratorStateQueries inner, bool forceGateEvidence = false)
        : IOrchestratorStateQueries
    {
        internal List<AttentionProjectionReadOptions> ProjectionOptions { get; } = [];
        internal List<GoalId[]> LoadCalls { get; } = [];
        internal List<GoalId> LoadedGoalIds { get; } = [];

        public Task<AttentionReadProjection?> ReadAttentionProjectionAsync(CancellationToken cancellationToken = default) =>
            ReadAttentionProjectionAsync(new AttentionProjectionReadOptions(), cancellationToken);

        public Task<AttentionReadProjection?> ReadAttentionProjectionAsync(AttentionProjectionReadOptions options,
            CancellationToken cancellationToken)
        {
            ProjectionOptions.Add(options);
            return inner.ReadAttentionProjectionAsync(
                forceGateEvidence ? options with { IncludeGateEvidence = true } : options, cancellationToken);
        }

        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default) =>
            inner.ListGoalMetadataAsync(cancellationToken);

        public Task<IReadOnlyList<HumanInputRequestSnapshot>> ListOpenHumanInputRequestsAsync(CancellationToken cancellationToken = default) =>
            inner.ListOpenHumanInputRequestsAsync(cancellationToken);

        public Task<IReadOnlyList<GoalId>> ListGateTestObligationGoalIdsAsync(IReadOnlyCollection<GoalId>? goalIds = null,
            CancellationToken cancellationToken = default) => inner.ListGateTestObligationGoalIdsAsync(goalIds, cancellationToken);

        public async Task<AgentOrchestratorKernel> LoadGoalsAsync(IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default)
        {
            LoadCalls.Add(goalIds.ToArray());
            var loaded = await inner.LoadGoalsAsync(goalIds, cancellationToken);
            LoadedGoalIds.AddRange(loaded.Goals.Select(goal => goal.Id));
            return loaded;
        }
    }

    private static string[] JsonArgs(string form, string goalId) => form switch
    {
        "bare" => ["attention", "--json"],
        "list" => ["attention", "list", "--json"],
        "summary" => ["attention", "list", "--summary", "--json"],
        "summary-reversed" => ["attention", "list", "--json", "--summary"],
        "show" => ["attention", "show", "--json"],
        "show-positional" => ["attention", "show", goalId, "--json"],
        "show-option" => ["attention", "show", "--goal", goalId, "--json"],
        _ => throw new ArgumentOutOfRangeException(nameof(form))
    };

    private static async Task<PostLandingObligationTests.Fixture> CreateLandedFixture(bool archive)
    {
        var fixture = await PostLandingObligationTests.Fixture.Create();
        try
        {
            await fixture.Land();
            _ = CollaborationItemStore.ForDirectory(fixture.Workspace.OrchestratorDirectory);
            fixture.Kernel.CreateGoal(new GoalId(Unrelated), "Unrelated live goal");
            fixture.Kernel.CreateGoal(new GoalId(Parked), "Unrelated parked goal");
            fixture.Kernel.ParkGoal(new GoalId(Parked), "No open attention rows");
            await fixture.Repository.SaveAsync(fixture.Kernel);
            if (archive)
                Assert.Equal(1, await fixture.Repository.ArchiveTerminalGoalSnapshotsAsync(
                    DateTimeOffset.UtcNow.AddDays(1), compressSnapshots: true));
            await fixture.Reload();
            return fixture;
        }
        catch { fixture.Dispose(); throw; }
    }

    private static async Task AssertStillPending(PostLandingObligationTests.Fixture fixture, string dutyId)
    {
        await fixture.Reload();
        Assert.Equal(GoalStatus.Completed, fixture.Goal.Status);
        var duty = Assert.Single(fixture.Goal.OutstandingPostLandingDuties);
        Assert.Equal(dutyId, duty.Id);
        Assert.Equal(CriterionEvidenceState.Pending, duty.State);
        Assert.Equal(fixture.Candidate, duty.Publication!.CandidateRevision);
    }

    private sealed class CountingQueries(IOrchestratorStateQueries inner, bool supportsProjection = true,
        bool supportsGateObligations = true) : IOrchestratorStateQueries
    {
        internal List<GoalId[]> LoadCalls { get; } = [];
        internal int GateObligationReads { get; private set; }
        public Task<AttentionReadProjection?> ReadAttentionProjectionAsync(CancellationToken cancellationToken = default) =>
            supportsProjection ? inner.ReadAttentionProjectionAsync(cancellationToken) : Task.FromResult<AttentionReadProjection?>(null);
        public Task<AttentionReadProjection?> ReadAttentionProjectionAsync(AttentionProjectionReadOptions options,
            CancellationToken cancellationToken) => supportsProjection
                ? inner.ReadAttentionProjectionAsync(options, cancellationToken) : Task.FromResult<AttentionReadProjection?>(null);
        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default) =>
            inner.ListGoalMetadataAsync(cancellationToken);
        public Task<IReadOnlyList<HumanInputRequestSnapshot>> ListOpenHumanInputRequestsAsync(CancellationToken cancellationToken = default) =>
            inner.ListOpenHumanInputRequestsAsync(cancellationToken);
        public Task<IReadOnlyList<GoalId>> ListGateTestObligationGoalIdsAsync(IReadOnlyCollection<GoalId>? goalIds = null,
            CancellationToken cancellationToken = default)
        {
            GateObligationReads++;
            if (!supportsGateObligations)
                throw new NotSupportedException();
            return inner.ListGateTestObligationGoalIdsAsync(goalIds, cancellationToken);
        }
        public Task<AgentOrchestratorKernel> LoadGoalsAsync(IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default)
        {
            LoadCalls.Add(goalIds.ToArray());
            return inner.LoadGoalsAsync(goalIds, cancellationToken);
        }
    }
}
