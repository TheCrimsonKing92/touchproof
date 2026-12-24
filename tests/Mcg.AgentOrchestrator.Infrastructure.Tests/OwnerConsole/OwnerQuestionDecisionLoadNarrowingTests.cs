using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class OwnerQuestionDecisionLoadNarrowingTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ManyGoals_OneRequestOneStewardHold_MatchesFullHydrationOracle_LoadsTwoSnapshots()
    {
        var scenario = ManyGoals();
        using var directory = new TestDirectory();
        await AssertMatchesOracleAsync(scenario, new Probe(scenario), directory.Path);
    }

    [Fact]
    public async Task SqliteStore_ManyGoals_NarrowFactsMatchFullHydrationOracle()
    {
        var scenario = ManyGoals();
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "state.db");
        _ = StateDbMigrations.EnsureUpToDate(path);
        var repository = new SqliteOrchestratorStateRepository(path);
        await repository.SaveAsync(AgentOrchestratorKernel.FromSnapshot(scenario), Token);

        var state = new EmptyOwnerConsoleStateQueries(path);
        Assert.Equal(scenario.Goals.Count, (await state.ListGoalBoardRowsAsync(new(null, 0, null), Token)).Count);
        await AssertMatchesOracleAsync(scenario, new Probe(scenario, state), directory.Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoOpenDecisions_LoadsNoSnapshots_AndReturnsNoQuestions(bool sqlite)
    {
        var parkedWithPassingVerification = Goal("parked-with-passing-verification", GoalStatus.Parked,
            WorkTaskStatus.WaitingForHuman);
        var verification = new TaskVerificationSnapshot("check", ".", 0, "", "", Now);
        parkedWithPassingVerification = parkedWithPassingVerification with
        {
            Tasks = [parkedWithPassingVerification.Tasks.Single() with
            {
                LastVerification = verification,
                VerificationHistory = [verification]
            }]
        };
        var scenario = new OrchestratorSnapshot(
            [Goal("regular"), Goal("waiting-for-verification", taskStatus: WorkTaskStatus.Completed),
             Goal("parked", status: GoalStatus.Parked, taskStatus: WorkTaskStatus.WaitingForHuman),
             parkedWithPassingVerification,
             Goal("stale-wait", GoalStatus.WaitingForHuman, WorkTaskStatus.WaitingForHuman)], []);
        using var directory = new TestDirectory();
        var state = await CreateProbeAsync(scenario, directory.Path, sqlite);
        var expected = FullHydrationOracle(scenario);
        var actual = await ReadStateAsync(state);
        Assert.Equal(GoalStatus.Active, expected.Goals["stale-wait"]);
        Assert.Contains(parkedWithPassingVerification.Id, expected.AwaitingVerification);
        Assert.DoesNotContain("parked", expected.AwaitingVerification);
        Assert.Equal(expected.Goals.OrderBy(entry => entry.Key), actual.Goals.OrderBy(entry => entry.Key));
        Assert.Equal(expected.AwaitingVerification.Order(), actual.AwaitingVerification.Order());

        var reported = new List<int>();
        var questions = await new OwnerQuestionReadModel(state, directory.Path, goalSnapshotsLoaded: reported.Add)
            .ReadAsync(Token);

        Assert.Empty(questions.Live);
        Assert.Empty(questions.Hidden);
        Assert.Empty(state.Loaded);
        Assert.Equal(0, reported.Sum());
    }

    [Fact]
    public async Task TerminalStewardHold_RequestWithoutHold_AndAwaitingVerificationWithoutDecision_AreRetained()
    {
        var scenario = new OrchestratorSnapshot(
            [Goal("terminal", GoalStatus.Completed, hold: "terminal-hold"), Goal("request"),
             Goal("awaiting", taskStatus: WorkTaskStatus.Completed), Goal("unrelated")],
            [new("open-request", "request", null, "May I proceed?", Now)]);
        var state = new Probe(scenario);
        var facts = await ReadStateAsync(state);

        Assert.Equal(["open-request", "terminal-hold"], facts.Candidates.Select(candidate => candidate.Question.ItemId));
        Assert.Equal(GoalStatus.Completed, facts.Goals["terminal"]);
        Assert.Equal(["awaiting"], facts.AwaitingVerification);
        Assert.Equal("request", Assert.Single(state.Loaded));

        using var directory = new TestDirectory();
        var questions = await new OwnerQuestionReadModel(state, directory.Path).ReadAsync(Token);
        Assert.Equal("open-request", Assert.Single(questions.Live).ItemId);
        var hidden = Assert.Single(questions.Hidden);
        Assert.Equal("terminal-hold", hidden.Question.ItemId);
        Assert.Equal("goal-completed", hidden.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrphanWaitingForHumanTask_IsRepairedThroughNarrowLoad(bool sqlite)
    {
        var goal = Goal("orphan-wait", GoalStatus.WaitingForHuman, WorkTaskStatus.WaitingForHuman);
        var scenario = new OrchestratorSnapshot(
            [Goal("unrelated"), goal with
            {
                Timeline = [new(goal.Id, goal.Tasks.Single().Id, ProgressKind.HumanInputRequested, "Continue?", Now)]
            }], []);
        var expected = Assert.Single(FullHydrationOracle(scenario).Candidates);
        using var directory = new TestDirectory();
        var state = await CreateProbeAsync(scenario, directory.Path, sqlite);

        var questions = await new OwnerQuestionReadModel(state, directory.Path).ReadAsync(Token);

        Assert.Equal(expected.Question with { AuthorPending = true }, Assert.Single(questions.Live));
        Assert.Equal("Continue?", expected.Question.Text);
        Assert.Equal(["orphan-wait"], state.Loaded);
    }

    [Fact]
    public async Task UnchangedBoard_SecondReadPassesNoFactIds_AndOneChangedGoalPassesOnlyItsId()
    {
        using var directory = new TestDirectory();
        var scenario = ManyGoals();
        var state = new Probe(scenario);
        var model = new OwnerQuestionReadModel(state, directory.Path, stateMarker: () => state.Marker);
        await model.ReadAsync(Token);
        Assert.Equal(scenario.Goals.Select(goal => goal.Id).Order(), state.FactIds.Order());

        state.FactIds.Clear();
        state.Marker = "second";
        await model.ReadAsync(Token);
        Assert.Empty(state.FactIds);

        state.Versions["regular-02"] = Now.AddMinutes(-1).ToString("O");
        state.Marker = "third";
        await model.ReadAsync(Token);
        Assert.Equal(["regular-02"], state.FactIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedFacts_MatchFreshReadModel_AcrossStewardHoldAndUnversionedRequestTransitions(bool sqlite)
    {
        using var directory = new TestDirectory();
        var goal = Goal("wait", GoalStatus.WaitingForHuman, WorkTaskStatus.WaitingForHuman);
        var taskId = goal.Tasks.Single().Id;
        goal = goal with { Timeline = [new(goal.Id, taskId, ProgressKind.HumanInputRequested, "Continue?", Now)] };
        var scenario = new OrchestratorSnapshot([Goal("owner"), goal], []);
        var state = await CreateProbeAsync(scenario, directory.Path, sqlite);
        var model = new OwnerQuestionReadModel(state, directory.Path, stateMarker: () => state.Marker);

        async Task<string[]> CompareAsync(string marker)
        {
            state.Marker = marker;
            var actual = await model.ReadAsync(Token);
            var fresh = await new OwnerQuestionReadModel(state, directory.Path).ReadAsync(Token);
            Assert.Equal(fresh.Live.ToArray(), actual.Live.ToArray());
            Assert.Equal(fresh.Hidden.ToArray(), actual.Hidden.ToArray());
            return fresh.Live.Select(question => question.ItemId).ToArray();
        }

        var initial = await CompareAsync("initial");
        var repaired = Assert.Single(initial);
        if (!sqlite)
        {
            state.Snapshot = scenario with { Goals = [Goal("owner", hold: "review"), goal] };
            state.Versions["owner"] = Now.AddMinutes(1).ToString("O");
            Assert.Contains("review", await CompareAsync("held"));
            state.Snapshot = scenario;
            state.Versions["owner"] = Now.AddMinutes(2).ToString("O");
            Assert.Equal(initial, await CompareAsync("cleared"));
        }

        // Only request rows change. Completion exposes the interrupted wait again.
        var request = new HumanInputRequestSnapshot("explicit", goal.Id, taskId, "Proceed?", Now);
        async Task CheckOpenAsync()
        {
            Assert.Equal("explicit", Assert.Single(await CompareAsync("open")));
            state.FactIds.Clear();
            state.Marker = "still-open";
            Assert.Equal("explicit", Assert.Single((await model.ReadAsync(Token)).Live).ItemId);
            Assert.Empty(state.FactIds);
        }

        if (sqlite)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory.Path, "state.db"), Pooling = false
            }.ToString());
            await connection.OpenAsync(Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO human_input_requests (id, goal_id, snapshot_json) VALUES ($id, $goal, $json)";
            command.Parameters.AddWithValue("$id", request.Id);
            command.Parameters.AddWithValue("$goal", goal.Id);
            command.Parameters.AddWithValue("$json", System.Text.Json.JsonSerializer.Serialize(request));
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
            await CheckOpenAsync();
            command.CommandText = """
                UPDATE human_input_requests
                SET snapshot_json = json_set(snapshot_json, '$.IsCompleted', json('true'), '$.Answer', 'Yes')
                WHERE id = $id
                """;
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
        }
        else
        {
            state.Snapshot = scenario with { HumanInputRequests = [request] };
            await CheckOpenAsync();
            state.Snapshot = scenario with { HumanInputRequests = [request with { IsCompleted = true, Answer = "Yes" }] };
        }
        Assert.Equal(repaired, Assert.Single(await CompareAsync("completed")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalOrDepartedGoalsKeepNoFact_AndInvalidateRereadsEveryNonTerminalGoal(bool marked)
    {
        using var directory = new TestDirectory();
        var scenario = new OrchestratorSnapshot([Goal("a"), Goal("b"), Goal("c")], []);
        var state = new Probe(scenario);
        var model = new OwnerQuestionReadModel(state, directory.Path, stateMarker: marked ? () => state.Marker : null);
        await model.ReadAsync(Token);
        state.FactIds.Clear();
        state.Snapshot = scenario with { Goals = [Goal("a", GoalStatus.Completed), Goal("c")] };
        state.Marker = "removed";
        await model.ReadAsync(Token);
        Assert.Equal("c", Assert.Single(model.RetainedGoalFactIds));
        Assert.Empty(state.FactIds);

        state.Snapshot = scenario;
        state.Marker = "returned";
        await model.ReadAsync(Token);
        Assert.Equal(["a", "b"], state.FactIds.Order());
        state.FactIds.Clear();
        model.Invalidate();
        await model.ReadAsync(Token);
        Assert.Equal(["a", "b", "c"], state.FactIds.Order());
    }

    private static async Task<Probe> CreateProbeAsync(OrchestratorSnapshot scenario, string directory, bool sqlite)
    {
        if (!sqlite) return new Probe(scenario);
        var path = Path.Combine(directory, "state.db");
        _ = StateDbMigrations.EnsureUpToDate(path);
        var repository = new SqliteOrchestratorStateRepository(path);
        // Seed valid rows, then reproduce the interrupted write. The kernel repairs the
        // waits as soon as it hydrates them, which would otherwise hide the fixture.
        var waiting = scenario.Goals.Where(goal => goal.Tasks.Single().Status == WorkTaskStatus.WaitingForHuman).ToArray();
        var seed = scenario with
        {
            Goals = scenario.Goals.Select(goal => waiting.Contains(goal)
                ? goal with { Tasks = [goal.Tasks.Single() with { Status = WorkTaskStatus.Assigned }] }
                : goal).ToArray()
        };
        await repository.SaveAsync(AgentOrchestratorKernel.FromSnapshot(seed), Token);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(Token);
        foreach (var goal in waiting)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE goals
                SET status = $goalStatus,
                    snapshot_json = json_set(snapshot_json, '$.Status', $goalStatus, '$.Tasks[0].Status', $taskStatus)
                WHERE id = $id
                """;
            command.Parameters.AddWithValue("$goalStatus", goal.Status.ToString());
            command.Parameters.AddWithValue("$taskStatus", WorkTaskStatus.WaitingForHuman.ToString());
            command.Parameters.AddWithValue("$id", goal.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
        }
        return new Probe(scenario, new EmptyOwnerConsoleStateQueries(path));
    }

    private static async Task AssertMatchesOracleAsync(OrchestratorSnapshot scenario, Probe state, string directory)
    {
        var expected = FullHydrationOracle(scenario);
        var actual = await ReadStateAsync(state);
        Assert.Equal(expected.Goals.OrderBy(entry => entry.Key), actual.Goals.OrderBy(entry => entry.Key));
        Assert.Equal(expected.AwaitingVerification.Order(), actual.AwaitingVerification.Order());
        Assert.Equal(expected.Candidates.ToArray(), actual.Candidates.ToArray());
        Assert.Equal(["request", "steward"], state.Loaded.Order(StringComparer.Ordinal));

        state.Loaded.Clear();
        var reported = new List<int>();
        var questions = await new OwnerQuestionReadModel(state, directory, goalSnapshotsLoaded: reported.Add)
            .ReadAsync(Token);
        Assert.Equal(["request-first", "steward-hold"], questions.Live.Select(question => question.ItemId));
        var hidden = Assert.Single(questions.Hidden);
        Assert.Equal("request-duplicate", hidden.Question.ItemId);
        Assert.Equal("duplicate", hidden.Reason);
        Assert.Equal(["request", "steward"], state.Loaded.Order(StringComparer.Ordinal));
        Assert.Equal(2, Assert.Single(reported));
    }

    private static async Task<OwnerQuestionStateSnapshot> ReadStateAsync(Probe state) =>
        await new OwnerQuestionReadModelState(state, null)
            .ReadAsync(await state.ListGoalBoardRowsAsync(new(null, 0, null), Token), Token);

    // Baseline over every goal, including goals that can be omitted from the narrow snapshot load.
    private static OwnerQuestionStateSnapshot FullHydrationOracle(OrchestratorSnapshot snapshot)
    {
        var kernel = AgentOrchestratorKernel.FromSnapshot(snapshot);
        var candidates = kernel.HumanInputRequests.Where(request => !request.IsCompleted)
            .Select(request => new OwnerQuestionCandidate(new OwnerQuestion(request.Id.Value, request.GoalId.Value,
                OwnerQuestionKind.HumanInput, request.Question, ProposedDefault: request.SuggestedDefaultAnswer),
                request.RequestedAt, HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind))).ToList();
        candidates.AddRange(kernel.Goals.Where(goal => goal.CurrentHold?.State == "steward-owner-question")
            .Select(goal => new OwnerQuestionCandidate(new OwnerQuestion(goal.CurrentHold!.Identity,
                goal.Id.Value, OwnerQuestionKind.StewardHold, "Review hold"), goal.CurrentHold.StartedAt)));
        return new(kernel.Goals.ToDictionary(goal => goal.Id.Value, goal => goal.Status),
            kernel.Goals.Where(goal => GoalLifecycle.ResolveState(goal) == GoalLifecycleState.AwaitingVerification)
                .Select(goal => goal.Id.Value).ToHashSet(StringComparer.OrdinalIgnoreCase), candidates,
            kernel.Goals.ToDictionary(goal => goal.Id.Value, goal => AuthorOwnerQuestionHold.TryParse(goal.CurrentHold)));
    }

    private static OrchestratorSnapshot ManyGoals() => new(
        [.. Enumerable.Range(0, 24).Select(index => Goal($"regular-{index:D2}")),
         Goal("request"), Goal("steward", hold: "steward-hold"),
         Goal("awaiting", taskStatus: WorkTaskStatus.Completed),
         Goal("verified", GoalStatus.Verified, WorkTaskStatus.Completed),
         Goal("parked", GoalStatus.Parked, WorkTaskStatus.Completed)],
        [new("request-duplicate", "request", null, "May I proceed?", Now.AddMinutes(1)),
         new("request-first", "request", null, "May I proceed?", Now)]);

    private static GoalSnapshot Goal(string id, GoalStatus status = GoalStatus.Active,
        WorkTaskStatus taskStatus = WorkTaskStatus.Pending, string? hold = null)
    {
        var kernel = new AgentOrchestratorKernel();
        kernel.CreateGoal(new GoalId(id), id, [new TaskSpec(new TaskId(id + "-task"), "Work", AgentRole.Developer)]);
        var goal = kernel.ExportSnapshot().Goals.Single();
        return goal with
        {
            Status = status,
            Tasks = [goal.Tasks.Single() with { Status = taskStatus }],
            CurrentHold = hold is null ? null :
                new GoalHoldSnapshot(hold, "steward-owner-question", "question=Review hold evidence=[receipt]", Now)
        };
    }

    private sealed class Probe(OrchestratorSnapshot snapshot, IOrchestratorStateQueries? inner = null)
        : IOrchestratorStateQueries
    {
        internal List<string> Loaded { get; } = [];
        internal OrchestratorSnapshot Snapshot { get; set; } = snapshot;
        internal Dictionary<string, string> Versions { get; } = new(StringComparer.Ordinal);
        internal List<string> FactIds { get; } = [];
        internal string Marker { get; set; } = "first";

        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default) =>
            ListGoalBoardRowsAsync(new(null, 0, null), cancellationToken);

        public Task<IReadOnlyList<GoalSummary>> ListGoalBoardRowsAsync(
            GoalBoardRowQuery query, CancellationToken cancellationToken = default) =>
            inner?.ListGoalBoardRowsAsync(query, cancellationToken) ?? Task.FromResult<IReadOnlyList<GoalSummary>>(
                Snapshot.Goals.Select(goal => new GoalSummary(goal.Id, goal.Status.ToString(), goal.Objective,
                    Versions.GetValueOrDefault(goal.Id, Now.ToString("O")))).ToArray());

        public Task<IReadOnlyList<HumanInputRequestSnapshot>> ListOpenHumanInputRequestsAsync(
            CancellationToken cancellationToken = default) =>
            inner?.ListOpenHumanInputRequestsAsync(cancellationToken) ?? Task.FromResult<IReadOnlyList<HumanInputRequestSnapshot>>(
                Snapshot.HumanInputRequests.Where(request => !request.IsCompleted).ToArray());

        public Task<IReadOnlyList<TerminalOwnerQuestionHold>> ListTerminalOwnerQuestionHoldsAsync(
            IReadOnlyCollection<GoalId> ids, CancellationToken cancellationToken = default) =>
            inner?.ListTerminalOwnerQuestionHoldsAsync(ids, cancellationToken) ?? Task.FromResult<IReadOnlyList<TerminalOwnerQuestionHold>>(
                Snapshot.Goals.Where(goal => ids.Contains(new GoalId(goal.Id)) && goal.CurrentHold?.State == "steward-owner-question")
                    .Select(goal => new TerminalOwnerQuestionHold(goal.Id, goal.CurrentHold!.Identity,
                        goal.CurrentHold.State, goal.CurrentHold.Blocker, goal.CurrentHold.StartedAt)).ToArray());

        public Task<IReadOnlyList<OwnerQuestionGoalFact>?> ListOwnerQuestionGoalFactsAsync(
            IReadOnlyCollection<GoalId> ids, CancellationToken cancellationToken = default)
        {
            FactIds.AddRange(ids.Select(id => id.Value));
            return inner?.ListOwnerQuestionGoalFactsAsync(ids, cancellationToken) ?? Task.FromResult<IReadOnlyList<OwnerQuestionGoalFact>?>(
                Snapshot.Goals.Where(goal => ids.Contains(new GoalId(goal.Id))).Select(ProjectGoalFact).ToArray());
        }

        private OwnerQuestionGoalFact ProjectGoalFact(GoalSnapshot goal)
        {
            var hasHold = goal.CurrentHold?.State == "steward-owner-question";
            var fact = new OwnerQuestionGoalFact(goal.Id, hasHold, false,
                goal.Tasks.All(task => task.Status == WorkTaskStatus.Completed));
            if (!goal.Tasks.Any(task => task.Status == WorkTaskStatus.WaitingForHuman)) return fact;
            var requests = Snapshot.HumanInputRequests.Where(request => request.GoalId == goal.Id).ToArray();
            if (requests.Any(request => !request.IsCompleted)) return fact;
            var repaired = AgentOrchestratorKernel.FromSnapshot(new([goal], requests));
            var repairedGoal = Assert.Single(repaired.Goals);
            return fact with
            {
                HasRepairableHumanWait = repaired.HumanInputRequests.Any(request => !request.IsCompleted),
                AllTasksCompleted = repairedGoal.Tasks.All(task => task.Status == WorkTaskStatus.Completed),
                StatusAfterWaitRepair = repairedGoal.Status
            };
        }

        public Task<AgentOrchestratorKernel> LoadGoalsAsync(IReadOnlyCollection<GoalId> ids,
            CancellationToken cancellationToken = default)
        {
            Loaded.AddRange(ids.Select(id => id.Value));
            return inner?.LoadGoalsAsync(ids, cancellationToken) ?? Task.FromResult(AgentOrchestratorKernel.FromSnapshot(new(
                Snapshot.Goals.Where(goal => ids.Contains(new GoalId(goal.Id))).ToArray(),
                Snapshot.HumanInputRequests.Where(request => ids.Contains(new GoalId(request.GoalId))).ToArray())));
        }
    }

    private sealed class TestDirectory : IDisposable
    {
        internal string Path { get; } = SharedTestSupport.CreateTempDirectory();

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(Path);
    }
}
