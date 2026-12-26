using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Kind = Mcg.AgentOrchestrator.App.Orchestration.ConductorStewardTriggerKind;

// Parallel-safe: private temporary stores, injected revisions and model.
public sealed class ConductorStewardMainDriftTriggerTests : IDisposable
{
    private const string Main = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Head = StewardHarness.Sha;
    private readonly StewardHarness _fixture = new("H");
    private readonly StewardCaseDHarness.CaseDClock _clock = new();
    private readonly AgentOrchestratorKernel _kernel;
    private readonly Goal _goal;
    private readonly TaskSpec _developer = new(TaskId.New(), "Touch only src/Feature.cs.", AgentRole.Developer);
    private readonly TaskSpec _reviewer = new(TaskId.New(), "Review feature", AgentRole.Reviewer);
    private readonly ConductorStewardTriggerDetector _detector;
    private MainDriftReceipt _receipt;
    private string _main = Main;
    private DateTimeOffset _writtenAt;

    public ConductorStewardMainDriftTriggerTests()
    {
        _kernel = new AgentOrchestratorKernel(_clock);
        _goal = _kernel.CreateGoal("Update feature", [_developer, _reviewer]);
        _kernel.ActivateGoal(_goal.Id, AgentCatalog.Default().Agents);
        _kernel.SetGoalRefinedSpec(_goal.Id, new RefinedSpec("Update feature",
            ["Feature builds."], VerificationClass.TestVerifiable, [], []));
        CompleteDeveloper();
        _receipt = new MainDriftReceipt(_goal.Id, Main, Head, new string('c', 40),
            ["src/Other.cs", "docs/Guide.md"], []);
        _detector = new ConductorStewardTriggerDetector(mainDrift:
            new ConductorStewardMainDriftDetector(_ => (_receipt, _main, Head), _ => _writtenAt));
        _writtenAt = _clock.UtcNow;
    }

    private void CompleteDeveloper()
    {
        _clock.Advance();
        _kernel.RecordTaskDispatch(_goal.Id, _developer.Id,
            new TaskDispatchRecord("worker", "test.exe", _fixture.Root, _clock.UtcNow, BaseCommit: Head, ResultCommit: Head));
        _kernel.RecordTaskVerification(_goal.Id, _developer.Id,
            new TaskVerificationRecord("test.exe", _fixture.Root, 0, "passed", "", _clock.UtcNow));
        _kernel.ReportTaskProgress(_goal.Id, _developer.Id, WorkTaskStatus.Completed, "Candidate ready");
    }

    [Xunit.Fact]
    public void OutsideScope()
    {
        _kernel.ReportTaskProgress(_goal.Id, _reviewer.Id, WorkTaskStatus.Failed, "Review failed");
        var trigger = Assert.Single(_detector.Detect(_goal));
        Assert.Equal(Kind.DeveloperMainDriftConflict, trigger.Kind);
        Assert.Equal("H", trigger.CaseLetter);
        Assert.Equal(Head, trigger.CandidateSha);
        Assert.Equal(_developer.Id.Value, trigger.TaskId);
        Assert.Contains($"main-revision={Main}", trigger.EvidenceReferences);
        Assert.Contains($"goal-revision={Head}", trigger.EvidenceReferences);
        foreach (var path in _receipt.ConflictPaths)
            Assert.Contains($"conflict-path={path}", trigger.EvidenceReferences);
    }

    [Xunit.Fact]
    public void InsideScopeRequiresSoleFailure()
    {
        _receipt = _receipt with { ConflictPaths = ["src/Other.cs", "src/Feature.cs"] };
        Assert.Single(_detector.Detect(_goal));
        _kernel.ReportTaskProgress(_goal.Id, _reviewer.Id, WorkTaskStatus.Failed, "Review failed");
        Assert.Empty(_detector.Detect(_goal));
    }

    [Xunit.Fact]
    public void CleanOrStale()
    {
        var current = _receipt;
        _receipt = current with { ConflictPaths = [] };
        Assert.Empty(_detector.Detect(_goal));
        _receipt = current with { MainRevision = new string('d', 40) };
        Assert.Empty(_detector.Detect(_goal));
    }

    [Xunit.Fact]
    public void CausePolicy()
    {
        var trigger = Assert.Single(_detector.Detect(_goal));
        var proposal = new ConductorStewardAdjudication("route", "Conflict", trigger.TaskId,
            "MainDriftConflict", "reversible", trigger.EvidenceReferences, Instruction: "Reconcile paths");
        foreach (var kind in Enum.GetValues<Kind>())
        {
            var expected = kind switch
            {
                Kind.DeveloperMainDriftConflict => null,
                Kind.DeveloperGateReopenNoCommit or Kind.DeveloperReviewerFindingNoCommit => "disallowed-action",
                _ => "disallowed-retry-cause"
            };
            Assert.Equal(expected, ConductorStewardRoutePolicy.RejectionReason(trigger with { Kind = kind },
                proposal, _goal, _fixture.Root, new AdjudicationEvidenceResolver(_fixture.Root)));
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task RouteOnce(bool rewriteDuringRound)
    {
        var trigger = Assert.Single(_detector.Detect(_goal));
        var root = _fixture.Root;
        Assert.Null(new ConductorStewardDeterministicRoute().TryBuild(trigger, root));
        var store = new ConductorStewardTriggerStore(Path.Combine(root, "drift.db"));
        var resolver = new AdjudicationEvidenceResolver(root);
        var host = new ConductorStewardHost(store, _detector, _fixture.Model, _fixture.Intents,
            resolver, _ => 7, _ => root, new GoalLifecycleEventWriter(Path.Combine(root, "events")),
            new ConductEventLogWriter(Path.Combine(root, "conduct.log")), utcNow: () => _clock.UtcNow);
        void Reply(ConductorStewardTrigger current) => _fixture.Model.Reply(JsonSerializer.Serialize(new
        {
            kind = "route", targetTaskId = current.TaskId, cause = "MainDriftConflict",
            text = "Main changed", instruction = "Recheck conflicts", reversibility = "reversible",
            evidenceReferences = current.EvidenceReferences
        }));
        Reply(trigger);
        host.ServiceTick(_kernel);
        await _fixture.Model.Started.Task;
        await host.CurrentRound!;
        if (rewriteDuringRound)
        {
            _clock.Advance();
            _writtenAt = _clock.UtcNow;
            _main = new string('d', 40);
            _receipt = _receipt with { MainRevision = _main };
            var replacement = Assert.Single(_detector.Detect(_goal));
            Assert.Equal(trigger.Identity, replacement.Identity);
            Assert.True(replacement.OccurredAt > trigger.OccurredAt);
            Reply(replacement);
            host.ServiceTick(_kernel);
            Assert.Empty(await _fixture.Intents.ListForGoalAsync(_goal.Id.Value));
            await host.CurrentRound!;
            Assert.Equal(2, _fixture.Model.Calls);
        }
        host.ServiceTick(_kernel);
        var intent = Assert.Single(await _fixture.Intents.ListForGoalAsync(_goal.Id.Value));
        var payload = JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(intent.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(OperatorIntentVerbs.Adjudicate, intent.Verb);
        Assert.Equal(trigger.TaskId, intent.TaskId);
        Assert.Equal("route", payload.Shape);
        Assert.Equal("MainDriftConflict", payload.Cause);
        Assert.Contains("steward-case=H", payload.EvidenceReferences);
        Assert.Contains($"steward-trigger={ConductorStewardTriggerStore.KeyFor(trigger)}", payload.EvidenceReferences);
        Assert.StartsWith(MainDriftDeveloperRoute.RenderNote(_receipt) + "\n\n", payload.Text);

        var coordinator = new OperatorIntentCoordinator(_fixture.Intents, utcNow: () => _clock.UtcNow, decisions: _fixture.Decisions,
            goalStateVersionResolver: _ => 7, evidenceResolver: resolver);
        coordinator.ExecutePending(_kernel, _goal);
        coordinator.CompletePersisted([_goal.Id]);
        Assert.Equal(OperatorIntentStatus.Applied, (await _fixture.Intents.GetAsync(intent.Id))!.Status);
        Assert.Equal(RetryCause.MainDriftConflict, _developer.PendingRetryCause);
        host.ServiceTick(_kernel);
        CompleteDeveloper();
        host.ServiceTick(_kernel);
        Assert.True(store.HasAppliedRoute(Assert.Single(_detector.Detect(_goal))));
        Assert.Equal("steward-owner-question", _goal.CurrentHold?.State);
        Assert.Single(await _fixture.Intents.ListForGoalAsync(_goal.Id.Value));
    }

    public void Dispose() => _fixture.Dispose();
}
