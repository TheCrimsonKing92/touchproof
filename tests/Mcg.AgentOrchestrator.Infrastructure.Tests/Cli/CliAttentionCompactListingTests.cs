using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

[Collection(CliTestCollections.ConsoleSerialized)]
public sealed class CliAttentionCompactListingTests : CliTaskQueryTestSupport
{
    [Fact]
    public void GlobalListing_OmitsGateEvidenceLines_OneGoalShowKeepsThem()
    {
        using var fixture = new Fixture();
        var goal = fixture.CreateActive(1);
        var current = GateObligation(goal);
        fixture.Kernel.ReplaceGoalWithSnapshot(fixture.Kernel.ExportGoalSnapshot(goal.Id) with
        {
            GateTestObligations = [current, current with { BriefVersion = current.BriefVersion - 1, Selectors = ["HistoricalTests"] }]
        });

        var listing = fixture.WriterOutput(["attention"]);
        Assert.DoesNotContain("Gate evidence:", listing, StringComparison.Ordinal);
        Assert.DoesNotContain("Human waits:", listing, StringComparison.Ordinal);
        Assert.Equal("Omitted: 1 Gate evidence lines; 0 follow-up waits on completed goals. See attention show <goal>.",
            OmissionLine(Lines(listing)));

        StateDbMigrations.EnsureUpToDate(fixture.Workspace.SqliteStatePath);
        var repository = new SqliteOrchestratorStateRepository(fixture.Workspace.SqliteStatePath);
        repository.SaveAsync(fixture.Kernel).GetAwaiter().GetResult();
        string[] showArgs = ["attention", "show", goal.Id.Value[..8]];
        foreach (var show in new[] { fixture.WriterOutput(showArgs), fixture.ReadOutput(showArgs, repository) })
        {
            var gateLine = Assert.Single(Lines(show), line => line.StartsWith("  Gate evidence:", StringComparison.Ordinal));
            Assert.Contains($"goal={goal.Id.Value}", gateLine, StringComparison.Ordinal);
            Assert.Contains("[RequiredTests]", gateLine, StringComparison.Ordinal);
            Assert.DoesNotContain("Omitted:", show, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GlobalListing_OmitsCompletedGoalFollowUpWaits_KeepsLiveWaitWithResume()
    {
        using var fixture = new Fixture();
        var followUp = fixture.AddCompletedGoalWithFollowUp(1);
        const string summary = "Omitted: 0 Gate evidence lines; 1 follow-up waits on completed goals. See attention show <goal>.";

        var allOmitted = fixture.WriterOutput(["attention"]);
        Assert.Equal(summary, OmissionLine(Lines(allOmitted)));
        Assert.DoesNotContain("Human waits:", allOmitted, StringComparison.Ordinal);
        Assert.Contains("Attention queue: 0 open reach-up item(s)", allOmitted, StringComparison.Ordinal);

        var liveGoal = fixture.CreateActive(2);
        var liveWait = fixture.Kernel.RequestHumanInput(liveGoal.Id, null, "Live operator question");
        var fullLiveWait = CaptureConsole(() => HumanWaitsTextView.Print([liveWait], liveWait.CreatedAt, goals: [liveGoal]));
        var probe = new ProbeStateRepository(fixture.Kernel) { SupportsAttentionProjection = true };
        var writer = fixture.WriterOutput(["attention"]);
        var selective = fixture.ReadOutput(["attention", "list"], probe);
        Assert.Equal(0, probe.FullLoadAttempts);
        Assert.Contains(followUp.GoalId.Value, probe.LoadedGoalIds);
        Assert.Contains(liveGoal.Id.Value, probe.LoadedGoalIds);

        foreach (var listing in new[] { writer, selective })
        {
            Assert.Equal(summary, OmissionLine(Lines(listing)));
            Assert.DoesNotContain(followUp.Id.Value[..8], listing, StringComparison.Ordinal);
            Assert.DoesNotContain(followUp.Question, listing, StringComparison.Ordinal);
            Assert.DoesNotContain(PostLandingFollowUpAttention.Label, listing, StringComparison.Ordinal);
            Assert.Contains("Human waits: 1 active wait(s)", listing, StringComparison.Ordinal);
            Assert.Contains($"    resume: attention answer {liveWait.GoalId.Value[..8]} {liveWait.Id.Value[..8]} <answer>",
                listing, StringComparison.Ordinal);
            Assert.EndsWith(fullLiveWait, listing, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GlobalListing_LineCountIndependentOfOmittedRecordCount()
    {
        using var fixture = new Fixture();
        var liveGoal = fixture.CreateActive(0);
        fixture.Kernel.RequestHumanInput(liveGoal.Id, null, "Live operator question");
        for (var index = 1; index <= 5; index++)
            fixture.AddCompletedGoalWithFollowUp(index, withGate: true);
        var five = Lines(fixture.WriterOutput(["attention"]));

        for (var index = 6; index <= 40; index++)
            fixture.AddCompletedGoalWithFollowUp(index, withGate: true);
        var forty = Lines(fixture.WriterOutput(["attention"]));

        const string fiveSummary = "Omitted: 5 Gate evidence lines; 5 follow-up waits on completed goals. See attention show <goal>.";
        const string fortySummary = "Omitted: 40 Gate evidence lines; 40 follow-up waits on completed goals. See attention show <goal>.";
        Assert.Equal(fiveSummary, OmissionLine(five));
        Assert.Equal(fortySummary, OmissionLine(forty));
        Assert.Equal(five.Length, forty.Length);
        Assert.Equal(five.Select(line => line == fiveSummary ? fortySummary : line).ToArray(), forty);
    }

    private static string[] Lines(string output) => output.ReplaceLineEndings("\n").Split('\n');

    private static string OmissionLine(string[] lines) =>
        Assert.Single(lines, line => line.StartsWith("Omitted:", StringComparison.Ordinal));

    private static GateTestObligation GateObligation(Goal goal) =>
        new("acceptance-gate", goal.AuthoritativeBrief.Version, ["RequiredTests"], null,
            "Acceptance evidence", DateTimeOffset.UnixEpoch);

    private sealed class FutureClock : IClock
    {
        public DateTimeOffset UtcNow => new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = CreateTempDirectory();
        private IReadOnlyList<AgentDefinition> _agents = AgentCatalog.Default().Agents;
        private WorkerProfileCatalog _profiles = WorkerProfileCatalog.Default();
        private Goal? _currentGoal;
        private readonly InMemoryModelProviderRegistry _providers = new([]);

        public AgentOrchestratorKernel Kernel { get; } = new(new FutureClock());
        public OrchestratorWorkspace Workspace { get; }

        public Fixture()
        {
            Workspace = OrchestratorWorkspace.ForDirectory(_root);
            CollaborationItemStore.ForDirectory(Workspace.OrchestratorDirectory);
        }

        public Goal CreateActive(int index)
        {
            var goal = Kernel.CreateGoal(new GoalId($"{index:x8}aaaaaaaaaaaaaaaaaaaaaaaa"), $"Goal {index}");
            Kernel.ActivateGoal(goal.Id, _agents);
            return goal;
        }

        public HumanInputRequest AddCompletedGoalWithFollowUp(int index, bool withGate = false)
        {
            var goal = CreateActive(index);
            const string question = "Confirm the landed result";
            var evidence = new PlannerEvidencePayload(0, "follow-up", PostLandingOperatorCheck.Availability,
                "operator", question, "The result is visible after landing", null, null, null);
            var wait = Kernel.RequestHumanInputDeduplicated(goal.Id, null, question,
                kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "operator", plannerEvidence: evidence).Request;
            Kernel.ReplaceGoalWithSnapshot(Kernel.ExportGoalSnapshot(goal.Id) with
            {
                Status = GoalStatus.Completed,
                GateTestObligations = withGate ? [GateObligation(goal)] : []
            });
            Assert.True(PostLandingFollowUpAttention.IsFollowUp(Kernel.GetGoal(goal.Id), wait));
            return wait;
        }

        public string WriterOutput(string[] args) => CaptureConsole(() => Assert.False(
            CliCommandDispatcher.ExecuteCommand(args, Kernel, Workspace, ref _agents, _providers, ref _profiles, ref _currentGoal)));

        public string ReadOutput(string[] args, IOrchestratorStateQueries repository) => CaptureConsole(() =>
        {
            Assert.True(CliReadOnlyCommandRunner.TryExecute(args, repository, Workspace, _providers,
                ref _agents, ref _profiles, ref _currentGoal, out var changed));
            Assert.False(changed);
        });

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
