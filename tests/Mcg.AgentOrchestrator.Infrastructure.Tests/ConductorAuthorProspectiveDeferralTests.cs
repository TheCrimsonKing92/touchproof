using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;
using Assert = Xunit.Assert;

// Each test owns its workspace, durable claims and model.
public sealed class ConductorAuthorProspectiveDeferralTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Defer = """{"kind":"defer"}""";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"author-defer-{Guid.NewGuid():N}");
    private readonly AgentOrchestratorKernel _kernel = new();
    private readonly OrchestratorWorkspace _workspace;
    private readonly Goal _goal;
    private readonly TaskSpec _developer;
    private readonly HumanInputRequest _request;
    private readonly Model _model = new();
    private readonly ConductorAuthorHost _host;
    private readonly SqliteOperatorIntentStore _intents;
    private string ClaimsPath => Path.Combine(_workspace.OrchestratorDirectory, "author-claims.db");

    public ConductorAuthorProspectiveDeferralTests()
    {
        Directory.CreateDirectory(_root);
        _workspace = OrchestratorWorkspace.ForDirectory(_root);
        _intents = SqliteOperatorIntentStore.ForDirectories(_workspace.OrchestratorDirectory, _workspace.LogDirectory);
        _host = new ConductorAuthorHost(new ConductorAuthorClaimStore(ClaimsPath),
            CollaborationItemStore.ForDirectory(_workspace.OrchestratorDirectory), _model, _intents,
            new SpecRefinerPrecedentStore(_workspace.SpecRefinerPrecedentsPath), _ => _root,
            new GoalLifecycleEventWriter(_workspace.GoalLifecycleEventsDirectory),
            new ConductEventLogWriter(_workspace.ConductEventsLogPath),
            prospectiveBasis: goal => ConductorAuthorProspectiveDeferral.Basis(goal, _workspace));
        _developer = new TaskSpec(TaskId.New(), "Implement change", AgentRole.Developer);
        _goal = _kernel.CreateGoal("Measure results", [_developer]);
        _kernel.ActivateGoal(_goal.Id, DefaultAgents());
        _request = _kernel.RequestHumanInputDeduplicated(_goal.Id, _developer.Id, "Which checks passed?",
            HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "operator",
            plannerEvidence: new(1, "report", "post-implementation", "operator", "Test results",
                "Verify behavior", null, null, null)).Request;
    }

    [Fact]
    public async Task DeferredClaimLeavesGoalWalkableAndRetriesOncePerDistinctBasis()
    {
        await ClaimOnce("none:none");
        Assert.DoesNotContain("author-owner-question", File.ReadAllText(_workspace.ConductEventsLogPath),
            StringComparison.Ordinal);
        Assert.Null(_goal.CurrentHold);
        Assert.False(_request.IsCompleted);
        Assert.Empty(await _intents.ListForGoalAsync(_goal.Id.Value, int.MaxValue, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Same(_goal, Assert.Single(ConductorWorkingSet.SelectPreWalkGoals(
            [_goal], null, new(), [], new Dictionary<string, GoalSnapshotCheckpointResult>(),
            new HashSet<string>(), new Dictionary<string, BatchSetAsideEntry>())));

        var now = DateTimeOffset.UtcNow;
        Receipt("acceptance-gate-attempts", "gate", now);
        await ClaimOnce("none:gate");
        Receipt("pre-review-evidence-attempts", "focused", now.AddMinutes(1));
        Receipt("acceptance-gate-attempts", "older", now.AddSeconds(1));
        await ClaimOnce("none:focused");
        File.Delete(Path.Combine(_workspace.OrchestratorDirectory, "pre-review-evidence-attempts",
            _goal.Id.Value, "focused.attempt.json"));
        await ClaimOnce("none:older");
        Receipt("pre-review-evidence-attempts", "focused", now.AddMinutes(1));
        _host.ServiceTick(_kernel);
        Assert.Empty(_host.CurrentRounds);
        DispatchTask(_kernel, _goal, _developer);
        var head = new string('a', 40);
        _kernel.RecordDispatchResultCommit(_goal.Id, _developer.Id, head);
        await ClaimOnce($"{head}:focused");
        Assert.Equal(5, _model.Calls);
    }

    [Fact]
    public async Task ReceiptDuringRoundPreservesClaimedBasis()
    {
        var recordedAt = DateTimeOffset.UtcNow;
        _model.OnFirstCall = () => Receipt("acceptance-gate-attempts", "later", recordedAt);
        await Round();
        // A running second round delays processing ready claims for this goal.
        await Task.WhenAll(_host.CurrentRounds).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        _host.ServiceTick(_kernel);
        Assert.Empty(_host.CurrentRounds);
        Assert.Equal("deferred", Outcome("none:none"));
        Assert.Contains("basis=none:none", File.ReadAllText(_workspace.ConductEventsLogPath));
        Assert.Equal("deferred", Outcome("none:later"));
        Assert.Equal(2, _model.Calls);
    }

    [Fact]
    public async Task AuthorityChangeStillHoldsForOwner()
    {
        _model.Output = """{"kind":"ask-owner","question":"May I widen agent authority?","recommendation":"Keep existing authority."}""";
        await Round();
        Assert.Equal("owner-question", Outcome("none:none"));
        Assert.Equal("author-owner-question", _goal.CurrentHold?.State);
        Assert.Contains("reason=model-ask-owner", File.ReadAllText(_workspace.ConductEventsLogPath));
    }

    [Fact]
    public void BareDeferralNeedsProspectiveContext()
    {
        Assert.Null(ConductorAuthorResultParser.Parse(Defer));
        Assert.Equal("defer", ConductorAuthorResultParser.Parse(Defer, ConductorAuthorItems.ProspectiveEvidenceFork)?.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("worker-spec-clarification")]
    [InlineData("planner-prerequisite-evidence")]
    [InlineData("Prospective-acceptance-evidence")]
    public void OtherForksRejectDeferAndRetainIdentity(string? fork)
    {
        var item = new ConductorAuthorItem(OperatorAnswerTargetKind.HumanInput, "request", "goal", "question", fork);
        Assert.Equal("goal:HumanInput:request", item.Identity);
        Assert.Null(ConductorAuthorResultParser.Parse(Defer, fork));
    }

    private async Task ClaimOnce(string basis)
    {
        var before = _model.Calls;
        await Round();
        Assert.Equal("deferred", Outcome(basis));
        Assert.Contains($"kind=defer reason=evidence-not-yet-available basis={basis}",
            File.ReadAllText(_workspace.ConductEventsLogPath));
        _host.ServiceTick(_kernel);
        Assert.Empty(_host.CurrentRounds);
        Assert.Equal(before + 1, _model.Calls);
    }

    private async Task Round()
    {
        _host.ServiceTick(_kernel);
        await Task.WhenAll(_host.CurrentRounds).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        _host.ServiceTick(_kernel);
    }

    private void Receipt(string family, string id, DateTimeOffset completedAt)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_workspace.OrchestratorDirectory, family, _goal.Id.Value));
        var kind = family == "acceptance-gate-attempts"
            ? ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind
            : ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind;
        var attempt = new ConductorParallelAcceptanceAttempt(id, _goal.Id.Value, "goal", 0, "old", "main",
            completedAt, completedAt, 1, ConductorParallelAcceptanceAttemptOutcome.Failed,
            "stdout", "stderr", "exit", "heartbeat", "result", Path.Combine(directory.FullName, $"{id}.attempt.json"),
            CompletedAt: completedAt, Kind: kind);
        File.WriteAllText(attempt.MetadataPath, JsonSerializer.Serialize(attempt, Json));
    }

    private string Outcome(string basis)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = ClaimsPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT outcome FROM author_claims WHERE identity = $identity";
        command.Parameters.AddWithValue("$identity", $"{_goal.Id.Value}:HumanInput:{_request.Id.Value}:{basis}");
        return Assert.IsType<string>(command.ExecuteScalar());
    }

    private sealed class Model : IConductorAuthorModelRound
    {
        internal string Output { get; set; } = Defer;
        internal int Calls { get; private set; }
        internal Action? OnFirstCall { get; set; }

        public Task<string> DispatchAsync(ConductorAuthorRoundInput input, string workingDirectory,
            CancellationToken cancellationToken)
        {
            Calls++;
            if (Calls == 1)
                OnFirstCall?.Invoke();
            return Task.FromResult(Output);
        }
    }

    public void Dispose()
    {
        _host.Stop();
        Directory.Delete(_root, recursive: true);
    }
}
