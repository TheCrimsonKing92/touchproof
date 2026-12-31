using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverFixture;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class FailedPreReviewRegateRequestTests : IDisposable
{
    private const string Head = "retained-red-sha";
    private readonly string _root = ConductorDriverFixture.CreateTempDirectory();
    private readonly AgentOrchestratorKernel _kernel;
    private readonly Goal _goal;
    private readonly TaskSpec _reviewer;
    private readonly ConductorParallelAcceptanceAttemptCoordinator _attempts;
    private readonly ConductorParallelAcceptanceAttemptCompletionGateForTests _completion = new();
    private readonly ConductorDriver _driver;
    private readonly PreReviewEvidenceContext _context = FocusedPreReviewContext(Head);
    private readonly AcceptanceGateEngineSettings _settings = new();
    private readonly string _trx;
    private int _runs;
    private string? _escalation;

    private ConductorParallelAcceptanceAttempt Latest => _attempts.TryReadLatest(_goal.Id.Value)!;

    public FailedPreReviewRegateRequestTests()
    {
        (_kernel, _goal) = SoftwareGoal();
        _reviewer = _goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
        foreach (var task in _goal.Tasks.TakeWhile(task => task.Id != _reviewer.Id))
            PassVerification(_kernel, _goal, task);

        var failed = PreReviewFailedTrxEvidence.FailedTrxEvidence(
            _context.FocusedRequest!, Path.Combine(_root, "failed.trx"), "ConductorDriverTests");
        _attempts = new(Path.Combine(_root, "attempts"), TrunkBranchName.Default,
            isProcessAlive: _ => false, attemptCompletionGateForTests: _completion, acquireStableSlotLease: (_, _) => null);
        _driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getPreReviewEvidenceContext: _ => _context,
            getFindingEvidenceEngineSettings: _ => _settings,
            runFocusedEvidence: (_, request) =>
            {
                _runs++;
                return failed with { Request = request };
            },
            focusedEvidenceAttemptCoordinator: _attempts,
            recordPreReviewEvidence: (goalId, taskId, receipt) => _kernel.RecordPreReviewEvidence(goalId, taskId, receipt),
            retryTaskWithRoundKind: (goalId, taskId, message, kind) =>
                _kernel.RetryTask(goalId, taskId, message, retryRoundKind: kind),
            dispatchAndStart: _ => DispatchStartOutcome.Started(),
            writeEscalation: (_, _, message) => _escalation = message);
        _driver._conductorTickKernel = _kernel;
        Assert.IsType<ConductorAdvanceOutcome.Held>(Advance());
        _completion.RequiredHandleForTests(_goal.Id.Value).CompleteForTests();
        Assert.IsType<ConductorAdvanceOutcome.Executed>(Advance());
        Assert.NotNull(Latest.ReconciledAt);
        Assert.Equal(["ConductorDriverTests.Fails"], _reviewer.PreReviewEvidenceReceipt!.FailingTestIdentities);
        foreach (var task in _goal.Tasks.TakeWhile(task => task.Id != _reviewer.Id)
                     .Where(task => task.Status != WorkTaskStatus.Completed))
            PassVerification(_kernel, _goal, task);
        Assert.Equal(1, _runs);

        var directory = Directory.CreateDirectory(Path.Combine(_root, "operator-evidence"));
        _trx = Path.Combine(directory.FullName, "rerun.trx");
        var run = XDocument.Load(Path.Combine(_root, "failed.trx"));
        foreach (var outcome in run.Descendants().Attributes("outcome"))
            outcome.Value = "Passed";
        var counters = run.Descendants().Single(element => element.Name.LocalName == "Counters");
        counters.SetAttributeValue("passed", 1);
        counters.SetAttributeValue("failed", 0);
        run.Save(_trx);
    }

    private ConductorAdvanceOutcome Advance() =>
        _driver.AdvanceOnce(_goal, ConductorAutonomyPolicy.Permissive).Outcome;

    private async Task<OperatorIntentExecutionResult> Submit(string[] references, string head = Head)
    {
        var store = new SqliteOperatorIntentStore(Path.Combine(_root, "operator-intents.db"), Path.Combine(_root, "logs"));
        var coordinator = new OperatorIntentCoordinator(store, decisions: CollaborationItemStore.ForDirectory(_root),
            goalStateVersionResolver: _ => 7, goalHeadResolver: _ => head, orchestratorDirectory: _root,
            failedPreReviewHold: goal => _attempts.TryReadLatest(goal.Id.Value),
            requestFailedPreReviewRegate: (goal, attempt) => _attempts.TryRequestFailedPreReviewRegate(
                goal, attempt.AttemptId, attempt.BranchHeadSha!, () => head));
        var id = Guid.NewGuid().ToString("N");
        var payload = new AdjudicateOperatorIntentPayload("reopen-regate", "Rerun after environment repair", references, 7, _root);
        await store.EnqueueAsync(new OperatorIntentRecord(id, id, OperatorIntentVerbs.Adjudicate,
            _goal.Id.Value, _reviewer.Id.Value, JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            [], "operator", "cli", "local-process", DateTimeOffset.UtcNow, ActorKind: OperatorActorKind.Human));
        var result = coordinator.ExecutePending(_kernel, _goal);
        coordinator.CompletePersisted([_goal.Id]);
        return result;
    }

    [Fact]
    public async Task PassingRerunRequestsFreshEvidence()
    {
        var before = Latest;
        var state = (_goal.Status, _reviewer.Status, _reviewer.PreReviewEvidenceReceipt);
        var result = await Submit(["trx:missing.trx", "trx:operator-evidence/rerun.trx"]);
        Assert.False(result.RejectedAdjudication);
        Assert.Equal(state, (_goal.Status, _reviewer.Status, _reviewer.PreReviewEvidenceReceipt));
        var requested = Latest;
        Assert.Equal(before.AttemptId, requested.AttemptId);
        Assert.NotNull(requested.RegateRequestedAt);
        var (candidate, context) = RetainedFailedFocusedEvidenceReader.CreatePreReviewRequest(
            _goal, _context, ConductorAutonomyPolicy.Permissive, _ => _settings);
        Assert.Null(RetainedFailedFocusedEvidenceReader.TryRead(requested, candidate,
            ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind,
            _context.FocusedRequest, context, out var refusal));
        Assert.Equal(RetainedFailedEvidenceReuseRefusal.RegateRequested, refusal);
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(Advance());
        var fresh = _completion.RequiredHandleForTests(_goal.Id.Value);
        Assert.NotEqual(before.AttemptId, fresh.Attempt.AttemptId);
        Assert.Equal($"pre-review-evidence:{fresh.Attempt.AttemptId}", held.StableIdentity);
        fresh.CompleteForTests();
        Assert.Equal(2, _runs);
        Assert.Null(_escalation);
    }

    [Theory]
    [InlineData("none", "missing-evidence")]
    [InlineData("other", "regate-evidence-missing")]
    [InlineData("judge-panel", "judge-panel-environment-verdict-unsupported")]
    [InlineData("outside", "regate-evidence-outside-operator-evidence")]
    [InlineData("failed", "regate-evidence-not-passing")]
    [InlineData("uncovered", "regate-evidence-failing-test-uncovered")]
    [InlineData("changed", "failed-pre-review-regate-candidate-changed")]
    public async Task RefusalPreservesEscalation(string scenario, string reason)
    {
        string[] references = ["trx:" + _trx];
        switch (scenario)
        {
            case "none": references = []; break;
            case "other": references = ["receipt-1"]; break;
            case "judge-panel": references = ["judge-panel:case"]; break;
            case "outside":
                File.Copy(_trx, Path.Combine(_root, "outside.trx"));
                references = ["trx:operator-evidence/../outside.trx"];
                break;
            case "failed": File.Copy(Path.Combine(_root, "failed.trx"), _trx, true); break;
            case "uncovered":
                File.WriteAllText(_trx, File.ReadAllText(_trx).Replace("Fails", "Other", StringComparison.Ordinal));
                break;
        }

        var result = await Submit(references, scenario == "changed" ? "new-sha" : Head);
        Assert.True(result.RejectedAdjudication);
        Assert.Contains(result.ProgressLines, line => line.Contains(reason, StringComparison.Ordinal));
        Assert.Null(Latest.RegateRequestedAt);
        Advance();
        Assert.Contains("PRE_REVIEW_RED_UNCHANGED_CANDIDATE", _escalation, StringComparison.Ordinal);
        Assert.Equal(1, _runs);
    }

    [Theory]
    [InlineData("superseded")]
    [InlineData("invalidated")]
    [InlineData("requested")]
    [InlineData("different-attempt")]
    [InlineData("different-candidate")]
    public void IneligibleAttemptIsUnchanged(string scenario)
    {
        var attempt = Latest;
        var changed = scenario switch
        {
            "superseded" => attempt with { SupersededBy = "successor" },
            "invalidated" => attempt with { InvalidatedAt = DateTimeOffset.UtcNow },
            "requested" => attempt with { RegateRequestedAt = DateTimeOffset.UtcNow },
            _ => attempt
        };
        File.WriteAllText(attempt.MetadataPath, JsonSerializer.Serialize(changed, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var before = File.ReadAllBytes(attempt.MetadataPath);
        Assert.False(_attempts.TryRequestFailedPreReviewRegate(_goal,
            scenario == "different-attempt" ? "other" : attempt.AttemptId,
            scenario == "different-candidate" ? "other" : Head, () => Head));
        Assert.Equal(before, File.ReadAllBytes(attempt.MetadataPath));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
