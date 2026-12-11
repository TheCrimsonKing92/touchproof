using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Each fixture owns its database directory; console capture uses the existing CLI collection.
[Collection(CliTestCollections.ConsoleSerialized)]
public sealed class CliAttentionSelectiveReadRouteTests : CliTaskQueryTestSupport
{
    [Theory]
    [InlineData("attention", true)]
    [InlineData("attention", false)]
    [InlineData("attention list", true)]
    [InlineData("attention list", false)]
    [InlineData("ATTENTION LIST", true)]
    [InlineData("ATTENTION LIST", false)]
    public void BareAndList_LoadOnlyReferencedLiveGoalsAndMatchWriter(string command, bool withWait)
    {
        using var fixture = new Fixture(withWait);
        var repository = new ProbeStateRepository(fixture.Kernel) { ThrowOnOutbox = true };

        var read = Run(command.Split(' '), repository, fixture.Workspace);

        Assert.True(read.Served);
        Assert.False(read.Changed);
        Assert.Equal(0, repository.FullLoadAttempts);
        Assert.Equal(1, repository.LoadGoalsCount);
        Assert.Equal(withWait ? [Id(1), Id(2)] : new[] { Id(2) }, repository.LoadedGoalIds);
        if (withWait)
            Assert.Contains("age=0s", read.Output, StringComparison.Ordinal);
        fixture.AssertWriterEquivalent(read.Output);
    }

    [Fact]
    public async Task List_reads_queue_summaries_and_loads_bodies_only_for_display()
    {
        using var fixture = new Fixture(withWait: true);
        var repository = new ProbeStateRepository(fixture.Kernel);
        await using var connection = fixture.Store!.OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE collaboration_items SET answer_history_json = 'invalid JSON'";
        Assert.Equal(4, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));

        var read = Run(["attention", "list"], repository, fixture.Workspace, direct: true);

        Assert.True(read.Served);
        Assert.Contains("subject: Cross-goal decision", read.Output);
        Assert.Contains("body: Body", read.Output);
        Assert.DoesNotContain("subject: Decision 2", read.Output);
    }

    [Fact]
    public void NoReferences_ServesEmptyOutputWithoutLoadingGoals()
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            _ = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            var kernel = new AgentOrchestratorKernel(new FutureClock());
            for (var index = 1; index <= 21; index++)
                CreateActive(kernel, index);
            kernel.ParkGoal(new GoalId(Id(21)), "No open rows");
            var repository = new ProbeStateRepository(kernel) { ThrowOnOutbox = true };

            var read = Run(["attention"], repository, workspace);

            Assert.True(read.Served);
            Assert.False(read.Changed);
            Assert.Equal(CliAttentionNextGoldenFixtures.EmptyAttention, read.Output);
            Assert.Equal(0, repository.LoadGoalsCount);
            Assert.Empty(repository.LoadedGoalIds);
            Assert.Equal(0, repository.FullLoadAttempts);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(CollaborationItemType.Decision)]
    [InlineData(CollaborationItemType.Clarification)]
    [InlineData(CollaborationItemType.Verify)]
    public async Task ParkedOpenItem_DeclinesUntilResolved(CollaborationItemType type)
    {
        using var fixture = new Fixture(withWait: false);
        var item = await fixture.Store!.RaiseAsync(type, Id(4), "Parked item", "Needs sweep");
        var repository = new ProbeStateRepository(fixture.Kernel);

        var declined = Run(["attention"], repository, fixture.Workspace, direct: true);

        Assert.False(declined.Served);
        Assert.Empty(declined.Output);
        Assert.Equal(0, repository.LoadGoalsCount);
        Assert.True(await fixture.Store.TryResolveByIdAsync(item.Id, "Resolved by owner"));
        var resolved = Run(["attention"], repository, fixture.Workspace, direct: true);
        Assert.True(resolved.Served);
        fixture.AssertWriterEquivalent(resolved.Output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SelectedGoalsUnavailable_DeclinesWithoutOutput(bool disappearAll)
    {
        using var fixture = new Fixture(withWait: true);
        var repository = new ProbeStateRepository(fixture.Kernel) { DisappearSelectedGoals = disappearAll };
        if (!disappearAll)
            repository.UnavailableGoalIds.Add(Id(1));

        var read = Run(["attention"], repository, fixture.Workspace);

        Assert.False(read.Served);
        Assert.Empty(read.Output);
        Assert.Equal(1, repository.LoadGoalsCount);
        Assert.Equal(0, repository.FullLoadAttempts);
    }

    [Fact]
    public void MissingStore_DeclinesBeforeMetadataOrHydration()
    {
        using var fixture = new Fixture(withWait: true, createStore: false);
        Assert.False(File.Exists(Path.Combine(fixture.Workspace.OrchestratorDirectory, "collaboration-items.db")));
        var repository = new ProbeStateRepository(fixture.Kernel);

        var read = Run(["attention"], repository, fixture.Workspace);

        Assert.False(read.Served);
        Assert.Empty(read.Output);
        Assert.Equal(0, repository.ListGoalMetadataCount);
        Assert.Equal(0, repository.LoadGoalsCount);
        Assert.Equal(0, repository.FullLoadAttempts);
    }

    [Theory]
    [InlineData("show")]
    [InlineData("--json")]
    public void UnchangedForms_LoadAllGoalsWhenEligible(string form)
    {
        // show still declines on any Parked metadata; only its count control leaves D Active.
        using var fixture = new Fixture(withWait: true, parkD: form != "show");
        var repository = new ProbeStateRepository(fixture.Kernel) { ThrowOnOutbox = true };

        // JSON's full-hydration contract belongs to the unsupported-projection fallback.
        // The duty-only projection used by the text fixtures has no JSON goal facts.
        var read = Run(["attention", form], repository, fixture.Workspace,
            supportsAttentionProjection: form != "--json");

        Assert.True(read.Served);
        Assert.False(read.Changed);
        Assert.Equal(30, repository.LoadedGoalIds.Count);
        Assert.Equal(1, repository.LoadGoalsCount);
        Assert.Equal(0, repository.FullLoadAttempts);
        if (form == "--json")
        {
            using var json = JsonDocument.Parse(read.Output);
            var payload = json.RootElement.GetProperty("payload");
            var wait = Assert.Single(payload.GetProperty("waits").EnumerateArray());
            Assert.Equal(Id(1), wait.GetProperty("goalId").GetString());
            Assert.Equal("Live question", wait.GetProperty("question").GetString());
            var items = payload.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(2, items.Length);
            Assert.Contains(items, item => item.GetProperty("subject").GetString() == "Decision 2");
            Assert.Contains(items, item => item.GetProperty("subject").GetString() == "Cross-goal decision");
        }
    }

    [Fact]
    public void ShowWithParkedGoal_StillDeclinesBeforeHydration()
    {
        using var fixture = new Fixture(withWait: true);
        var repository = new ProbeStateRepository(fixture.Kernel);

        var read = Run(["attention", "show"], repository, fixture.Workspace, direct: true);

        Assert.False(read.Served);
        Assert.Empty(read.Output);
        Assert.Equal(0, repository.LoadGoalsCount);
    }

    [Fact]
    public void TerminalOpenWait_IsFilteredAndMatchesWriter()
    {
        using var fixture = new Fixture(withWait: false);
        var snapshot = fixture.Kernel.ExportSnapshot();
        var terminalWait = new HumanInputRequestSnapshot("dead0000aaaaaaaaaaaaaaaaaaaaaaaa", Id(3), null,
            "Stale terminal question", new FutureClock().UtcNow);
        fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            HumanInputRequests = [.. snapshot.HumanInputRequests, terminalWait]
        });
        Assert.Contains(fixture.Kernel.HumanInputRequests,
            wait => wait.GoalId.Value == Id(3) && !wait.IsCompleted);
        var repository = new ProbeStateRepository(fixture.Kernel);

        var read = Run(["attention"], repository, fixture.Workspace);

        Assert.True(read.Served);
        Assert.False(read.Changed);
        Assert.Equal(new[] { Id(2) }, repository.LoadedGoalIds);
        Assert.DoesNotContain("Stale terminal question", read.Output, StringComparison.Ordinal);
        fixture.AssertWriterEquivalent(read.Output);
    }

    [Fact]
    public async Task ShowOneGoal_ReadsOnlyThatGoalAndSkipsUnconsumedHydration()
    {
        using var fixture = new Fixture(withWait: false, parkD: false);
        var cancellation = TestContext.Current.CancellationToken;
        var now = new FutureClock().UtcNow;
        var target = new GoalId(Id(1));
        var archived = new GoalId(Id(3));
        var history = new TaskVerificationSnapshot("seeded-command", ".", 1, new string('v', 96 * 1024), "", now);
        var snapshot = fixture.Kernel.ExportSnapshot();
        var goals = snapshot.Goals.Select(goal => goal.Id == target.Value ? goal with
        {
            Tasks = goal.Tasks.Select((task, index) => index == 0 ? task with
                { LastVerification = history, VerificationHistory = [history] } : task).ToArray()
        } : goal.Id == archived.Value ? goal with
        {
            Status = GoalStatus.Completed,
            Tasks = goal.Tasks.Select(task => task with { Status = WorkTaskStatus.Completed }).ToArray(),
            Timeline = [new(goal.Id, null, ProgressKind.GoalCreated, "Archived goal", now)]
        } : goal).ToArray();
        fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = goals });
        var repository = await SaveAsync(fixture, cancellation);
        Assert.True(await repository.ArchiveTerminalGoalSnapshotsAsync(now.AddDays(1), cancellationToken: cancellation) > 0);

        var reads = new List<GoalSnapshotReadObservation>();
        var queries = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath, reads.Add);
        var baseline = await queries.LoadGoalsAsync([target], cancellation);
        Assert.NotEmpty(baseline.EngineeringPractices);
        Assert.Contains(baseline.ExportGoalSnapshot(target).Tasks[0].VerificationHistory!,
            entry => entry.Command == history.Command && entry.StandardOutput.Length > 0);
        Assert.Contains(reads, read => read.Operation == "engineering-practices");
        Assert.Contains(reads, read => read.Operation == "task-history-hydrate" && read.GoalId == target.Value);

        reads.Clear();
        await queries.LoadGoalsAsync([archived], cancellation);
        Assert.Contains(reads, read => read.Operation == "archive-deserialized" &&
            read.GoalId == archived.Value && read.MaterializedCharacters > 0);
        Assert.Contains(reads, read => read.Operation == "history-marker-decode" && read.GoalId == archived.Value);

        foreach (var goalId in new[] { target, archived })
        {
            reads.Clear();
            var output = CliAttentionShowTextGoalScopedReadTests.ReadAttention(
                ["attention", "show", goalId.Value[..8]], queries, fixture.Workspace);

            Assert.Equal(goalId.Value, Assert.Single(reads, read => read.Operation == "requested").GoalId);
            Assert.True(Assert.Single(reads, read => read.Operation == "hot-deserialized").MaterializedCharacters > 0);
            Assert.All(reads.Where(read => read.GoalId is not null), read => Assert.Equal(goalId.Value, read.GoalId));
            Assert.DoesNotContain(reads, read => read.Operation is "engineering-practices" or
                "task-history-hydrate" or "history-marker-decode");
            var archiveReads = reads.Where(read => read.Operation.StartsWith("archive-", StringComparison.Ordinal));
            Assert.Equal(goalId == archived ? new[] { "archive-attempt", "archive-deserialized" } : [],
                archiveReads.Select(read => read.Operation));
            Assert.Contains("No open attention items", output);
        }
    }

    [Fact]
    public async Task ShowOneGoal_OutputMatchesBaselineForWaitsObligationsAndHolds()
    {
        using var fixture = new Fixture(withWait: false, parkD: false);
        var cancellation = TestContext.Current.CancellationToken;
        var now = new FutureClock().UtcNow;
        var planner = new TaskSpec(new TaskId("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), "Plan the scoped change", AgentRole.Planner);
        var target = fixture.Kernel.CreateGoal(new GoalId(Id(31)), "Target goal", [planner]);
        fixture.Kernel.ActivateGoal(target.Id, AgentCatalog.Default().Agents);
        var version = target.AuthoritativeBrief.Version;
        var snapshot = fixture.Kernel.ExportSnapshot();
        var wait = new HumanInputRequestSnapshot("beef0000aaaaaaaaaaaaaaaaaaaaaaaa", target.Id.Value, null,
            "May we proceed with this goal?", now, HumanWaitKind.Other);
        var amendment = new HumanInputRequestSnapshot("amendment-request", target.Id.Value, planner.Id.Value,
            "Revise criterion 1?", now.AddMinutes(-2), HumanWaitKind.PlannerBriefAmendment,
            IsCompleted: true, Answer: "Keep the behavior pending revision", AnsweredAt: now.AddMinutes(-1),
            AnswerHistory: [new("amendment-answer", "Keep the behavior pending revision", now.AddMinutes(-1))],
            Amendment: new(1, version));
        fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal.Id != target.Id.Value ? goal : goal with
            {
                Status = GoalStatus.WaitingForHuman,
                Tasks = [goal.Tasks[0] with { Status = WorkTaskStatus.WaitingForHuman }],
                CurrentHold = new("original-hold-identity", "author-owner-question",
                    "author-owner-question item=HumanInput:beef0000aaaaaaaaaaaaaaaaaaaaaaaa reason=owner question=Original owner question recommendation=Answer", now),
                GateTestObligations = [new("show-gate", version, ["ScopedShowRequiredTests"], null, "Run scoped tests", now)]
            }).ToArray(),
            HumanInputRequests = [.. snapshot.HumanInputRequests, wait, amendment]
        });
        Assert.NotNull(fixture.Kernel.GetPlannerBriefAmendmentRevisionPending(target.Id));
        await SaveAsync(fixture, cancellation);

        var reads = new List<GoalSnapshotReadObservation>();
        var queries = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath, reads.Add);
        var actual = CliAttentionShowTextGoalScopedReadTests.ReadAttention(
            ["attention", "show", target.Id.Value[..8]], queries, fixture.Workspace);

        // Captured from attention show before changing the selected-goal load.
        string[] baseline =
        [
            "  [amendment-revision-pending] amendment-revision-pending goal=0000001faaaaaaaaaaaaaaaaaaaaaaaa criterion=1 request=amendment-request requestedBriefVersion=1 currentBriefVersion=1. Amendment answered; next: attention answer 0000001f amendmen --text-file <path> --amendment accept | attention answer 0000001f amendmen --text-file <path> --amendment decline | revise 0000001f --brief-file <path> --reason <reason>",
            "  [author-owner-question] goal=0000001f item=beef0000aaaaaaaaaaaaaaaaaaaaaaaa started=2100-01-01 00:00:00Z held=0s",
            "    question: Original owner question",
            "    recommendation: Answer",
            "    answer: answer beef0000aaaaaaaaaaaaaaaaaaaaaaaa --text-file <path>",
            "  Gate evidence: identity=null goal=0000001faaaaaaaaaaaaaaaaaaaaaaaa owner=acceptance-gate availability=post-implementation next=Acceptance executes [ScopedShowRequiredTests]",
            "",
            "Human waits: 1 active wait(s)",
            "  [Other] beef0000 goal=0000001f task=goal age=0s",
            "    flags: auto-defaultable=False; dismissible=True; answer-required=True; externally-blocked=False",
            "    question: May we proceed with this goal?",
            "    resume: attention answer 0000001f beef0000 <answer>",
            "",
            ""
        ];
        Assert.Equal(Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, baseline)), Encoding.UTF8.GetBytes(actual));
        Assert.Equal(target.Id.Value, Assert.Single(reads, read => read.Operation == "task-history-hydrate").GoalId);
        Assert.DoesNotContain(reads, read => read.Operation == "engineering-practices");
    }

    [Fact]
    public async Task ShowParkedGoal_DeclinesToWriter()
    {
        using var fixture = new Fixture(withWait: false);
        await SaveAsync(fixture, TestContext.Current.CancellationToken);
        var reads = new List<GoalSnapshotReadObservation>();
        var queries = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.Workspace.SqliteStatePath, reads.Add);
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        var providers = new InMemoryModelProviderRegistry([]);

        var output = CaptureConsole(() => Assert.False(AttentionShowReadRoute.TryExecute(
            ["attention", "show", Id(4)[..8]], queries, fixture.Workspace, providers,
            ref agents, ref profiles, ref currentGoal)));

        Assert.Empty(output);
        Assert.Empty(reads);
    }

    private static async Task<SqliteOrchestratorStateRepository> SaveAsync(Fixture fixture, CancellationToken token)
    {
        StateDbMigrations.EnsureUpToDate(fixture.Workspace.SqliteStatePath);
        var repository = new SqliteOrchestratorStateRepository(fixture.Workspace.SqliteStatePath);
        await repository.SaveAsync(fixture.Kernel, token);
        return repository;
    }

    private static (bool Served, bool Changed, string Output) Run(
        string[] args, ProbeStateRepository repository, OrchestratorWorkspace workspace, bool direct = false,
        bool supportsAttentionProjection = true)
    {
        repository.SupportsAttentionProjection = supportsAttentionProjection;
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        var providers = new InMemoryModelProviderRegistry([]);
        var served = false;
        var changed = false;
        var output = CaptureConsole(() =>
        {
            served = direct
                ? CliAttentionQueryCommand.TryExecute(args, repository, workspace, providers,
                    ref agents, ref profiles, ref currentGoal)
                : CliReadOnlyCommandRunner.TryExecute(args, repository, workspace, providers,
                    ref agents, ref profiles, ref currentGoal, out changed);
        });
        return (served, changed, output);
    }

    private static string Id(int index) => $"{index:x8}aaaaaaaaaaaaaaaaaaaaaaaa";

    private static Goal CreateActive(AgentOrchestratorKernel kernel, int index)
    {
        var goal = kernel.CreateGoal(new GoalId(Id(index)), $"Goal {index}");
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        Assert.Equal(GoalStatus.Active, goal.Status);
        return goal;
    }

    private sealed class FutureClock : IClock
    {
        public DateTimeOffset UtcNow => new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = CreateTempDirectory();
        public OrchestratorWorkspace Workspace { get; }
        public AgentOrchestratorKernel Kernel { get; set; }
        public CollaborationItemStore? Store { get; }

        public Fixture(bool withWait, bool parkD = true, bool createStore = true)
        {
            Workspace = OrchestratorWorkspace.ForDirectory(_root);
            Kernel = new AgentOrchestratorKernel(new FutureClock());
            for (var index = 1; index <= 30; index++)
                CreateActive(Kernel, index);
            if (withWait)
            {
                // This wait kind leaves A Active while still appearing in the human attention view.
                Kernel.RequestHumanInput(new GoalId(Id(1)), null, "Live question",
                    kind: HumanWaitKind.ProspectiveAcceptanceEvidence);
                Assert.Equal(GoalStatus.Active, Kernel.Goals.Single(goal => goal.Id.Value == Id(1)).Status);
            }
            Kernel.CancelGoal(new GoalId(Id(3)), "Stopped C");
            Kernel.SupersedeGoal(new GoalId(Id(5)), "Replaced E");
            if (parkD)
                Kernel.ParkGoal(new GoalId(Id(4)), "No open rows");
            Assert.Equal(30, Kernel.Goals.Count);
            if (!createStore)
                return;
            Store = CollaborationItemStore.ForDirectory(Workspace.OrchestratorDirectory);
            foreach (var index in new[] { 2, 3, 5 })
                Store.RaiseAsync(CollaborationItemType.Decision, Id(index),
                    $"Decision {index}", "Body").GetAwaiter().GetResult();
            Store.RaiseAsync(CollaborationItemType.Decision, null, "Cross-goal decision", "Body")
                .GetAwaiter().GetResult();
        }

        public void AssertWriterEquivalent(string read)
        {
            var beforeItems = JsonSerializer.Serialize(Store!.ListAsync().GetAwaiter().GetResult());
            var beforeWaits = JsonSerializer.Serialize(Kernel.ExportSnapshot().HumanInputRequests);
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            var providers = new InMemoryModelProviderRegistry([]);

            var writer = CaptureConsole(() => Assert.False(CliCommandDispatcher.ExecuteCommand(
                ["attention"], Kernel, Workspace, ref agents, providers, ref profiles, ref currentGoal)));

            Assert.Equal(Encoding.UTF8.GetBytes(writer), Encoding.UTF8.GetBytes(read));
            Assert.Equal(beforeItems, JsonSerializer.Serialize(Store.ListAsync().GetAwaiter().GetResult()));
            Assert.Equal(beforeWaits, JsonSerializer.Serialize(Kernel.ExportSnapshot().HumanInputRequests));
        }

        public void Dispose() => Directory.Delete(_root, true);
    }
}
