using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class FinishedEvidenceWalkPromotionTests : ConductorBatchLoopTests, IDisposable
{
    private readonly string _root = CreateTempDirectory("finished-evidence-walk");
    private readonly AgentOrchestratorKernel _kernel = new();
    private readonly ConductorParallelAcceptanceAttemptCompletionGateForTests _completion = new();
    private readonly ConductorDriver _driver;
    private PreReviewEvidenceContext _context = ConductorDriverTests.FocusedPreReviewContext("current-candidate");
    private GoalId? _unreadableContextGoalId;

    public FinishedEvidenceWalkPromotionTests(ITestOutputHelper output) : base(output)
    {
        var focused = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(_root, "evidence"), TrunkBranchName.Default,
            utcNow: () => DateTimeOffset.UnixEpoch, isProcessAlive: _ => true,
            attemptCompletionGateForTests: _completion, acquireStableSlotLease: (_, _) => null);
        _driver = ConductorDriverTests.MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            focusedEvidenceAttemptCoordinator: focused,
            getPreReviewEvidenceContext: goal => goal.Id == _unreadableContextGoalId
                ? throw new InvalidOperationException("Evidence context read failed.")
                : _context,
            runFocusedEvidence: (_, request) => ConductorDriverTests.PassingPreReviewEvidence(request),
            recordPreReviewEvidence: (goalId, taskId, receipt) => _kernel.RecordPreReviewEvidence(goalId, taskId, receipt),
            executionDirectory: _root);
    }

    [Xunit.Fact]
    public void FinishedGoalMovesFromLastToFirstWithinItsLevel()
    {
        var first = _kernel.CreateGoal("First without evidence");
        var second = _kernel.CreateGoal("Second without evidence");
        var last = StartPreReviewEvidence("Last with finished evidence");
        CompleteEvidence(last);
        var walkOrder = GoalWalkOrder.Order([first, second, last]);

        Assert.Equal(new[] { last, first, second }, Promote(walkOrder));
        Assert.Equal(new[] { first, second, last }, walkOrder);
    }

    [Xunit.Fact]
    public void MultipleFinishedGoalsKeepTheirRelativeOrder()
    {
        var first = _kernel.CreateGoal("First without evidence");
        var second = StartPreReviewEvidence("First with finished evidence");
        CompleteEvidence(second);
        var third = _kernel.CreateGoal("Second without evidence");
        var last = StartPreReviewEvidence("Second with finished evidence");
        CompleteEvidence(last);
        var walkOrder = GoalWalkOrder.Order([first, second, third, last]);

        Assert.Equal(new[] { second, last, first, third }, Promote(walkOrder));
    }

    [Xunit.Fact]
    public void FinishedGoalStaysBehindHigherEffectiveDispatchPriority()
    {
        var normal = _kernel.CreateGoal("Normal without evidence");
        var finished = StartPreReviewEvidence("Normal with finished evidence");
        CompleteEvidence(finished);
        var aged = _kernel.CreateGoal("Normal promoted by dispatch overtakes");
        for (var overtake = 0; overtake < 3; overtake++)
            GoalEffectivePriorityIndex.IncrementDispatchOvertakes(aged);
        var critical = StartPreReviewEvidence("Critical with finished evidence");
        CompleteEvidence(critical);
        _kernel.SetGoalPriority(critical.Id, GoalPriority.Critical, "test", "setup");
        var walkOrder = GoalWalkOrder.Order([normal, finished, aged, critical]);

        Assert.Equal(new[] { aged, critical, normal, finished }, walkOrder);
        Assert.Equal(new[] { critical, aged, finished, normal }, Promote(walkOrder));
    }

    [Xunit.Fact]
    public void NoFinishedEvidenceKeepsGoalWalkOrder()
    {
        var normal = _kernel.CreateGoal("Normal without evidence");
        var low = _kernel.CreateGoal("Low without evidence");
        var high = _kernel.CreateGoal("High without evidence");
        _kernel.SetGoalPriority(low.Id, GoalPriority.Low, "test", "setup");
        _kernel.SetGoalPriority(high.Id, GoalPriority.High, "test", "setup");
        var walkOrder = GoalWalkOrder.Order([normal, low, high]);

        Assert.Equal(walkOrder, Promote(walkOrder));
    }

    [Xunit.Fact]
    public void ReconciledAttemptStopsPromotingItsGoal()
    {
        var first = _kernel.CreateGoal("First without evidence");
        var evidence = StartPreReviewEvidence("Evidence to reconcile");
        CompleteEvidence(evidence);
        var walkOrder = GoalWalkOrder.Order([first, evidence]);
        Assert.Equal(new[] { evidence, first }, Promote(walkOrder));

        _driver.AdvanceOnce(evidence, ConductorAutonomyPolicy.Permissive);

        var attempt = _driver.FocusedEvidenceAttemptCoordinator.TryReadLatest(evidence.Id.Value);
        Assert.NotNull(attempt?.ReconciledAt);
        Assert.Equal(new[] { first, evidence }, Promote(walkOrder));
    }

    [Xunit.Fact]
    public void SupersededCandidateStopsPromotingItsGoal()
    {
        var first = _kernel.CreateGoal("First without evidence");
        var evidence = StartPreReviewEvidence("Evidence for the previous candidate");
        CompleteEvidence(evidence);
        var walkOrder = GoalWalkOrder.Order([first, evidence]);
        Assert.Equal(new[] { evidence, first }, Promote(walkOrder));

        _context = _context with { CandidateSha = "replacement-candidate" };

        Assert.Equal(new[] { first, evidence }, Promote(walkOrder));
    }

    [Xunit.Fact]
    public void SupersededAttemptStopsPromotingItsGoal()
    {
        var first = _kernel.CreateGoal("First without evidence");
        var evidence = StartPreReviewEvidence("Evidence to supersede");
        CompleteEvidence(evidence);
        var walkOrder = GoalWalkOrder.Order([first, evidence]);
        Assert.Equal(new[] { evidence, first }, Promote(walkOrder));

        var coordinator = _driver.FocusedEvidenceAttemptCoordinator;
        var attempt = Assert.IsType<ConductorParallelAcceptanceAttempt>(coordinator.TryReadLatest(evidence.Id.Value));
        File.WriteAllText(attempt.MetadataPath, JsonSerializer.Serialize(
            attempt with { SupersededBy = "successor-attempt" }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Equal("successor-attempt", coordinator.TryReadLatest(evidence.Id.Value)?.SupersededBy);
        Assert.Equal(walkOrder, Promote(walkOrder));
    }

    [Xunit.Fact]
    public void RunningAttemptPromotesOnlyAfterATerminalArtifactAppears()
    {
        var first = _kernel.CreateGoal("First without evidence");
        var evidence = StartPreReviewEvidence("Evidence still running");
        var attempt = _completion.RequiredHandleForTests(evidence.Id.Value).Attempt;
        var walkOrder = GoalWalkOrder.Order([first, evidence]);

        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, attempt.Outcome);
        Assert.False(ConductorParallelAcceptanceAttemptCoordinator.HasUnreconciledTerminalArtifact(attempt));
        Assert.False(File.Exists(attempt.ExitCodePath));
        Assert.Equal(new[] { first, evidence }, Promote(walkOrder));

        CompleteEvidence(evidence);

        Assert.Equal(new[] { evidence, first }, Promote(walkOrder));
    }

    [Xunit.Fact]
    public void EvidenceContextReadFailureReportsFaultAndKeepsBaselineOrder()
    {
        var first = _kernel.CreateGoal("First without evidence");
        var evidence = StartPreReviewEvidence("Finished evidence with an unreadable context");
        var last = _kernel.CreateGoal("Last without evidence");
        CompleteEvidence(evidence);
        var walkOrder = GoalWalkOrder.Order([first, evidence, last]);
        Assert.Equal(new[] { evidence, first, last }, Promote(walkOrder));
        _unreadableContextGoalId = evidence.Id;
        var failures = new List<(Goal Goal, Exception Error)>();

        var promoted = FinishedEvidenceWalkPromotion.Order(walkOrder, _driver, ConductorAutonomyPolicy.Permissive,
            (goal, error) => failures.Add((goal, error)));

        Assert.Equal(walkOrder, promoted);
        var failure = Assert.Single(failures);
        Assert.Same(evidence, failure.Goal);
        Assert.IsType<InvalidOperationException>(failure.Error);
    }

    private IReadOnlyList<Goal> Promote(IReadOnlyList<Goal> walkOrder) =>
        FinishedEvidenceWalkPromotion.Order(walkOrder, _driver, ConductorAutonomyPolicy.Permissive,
            (_, error) => throw new InvalidOperationException("Unexpected evidence context read failure.", error));

    private Goal StartPreReviewEvidence(string objective)
    {
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(_kernel, DefaultAgents(), objective);
        var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
        foreach (var task in goal.Tasks.TakeWhile(task => task.Id != reviewer.Id))
            PassVerification(_kernel, goal, task);
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(
            _driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive).Outcome);
        Assert.Equal($"pre-review-evidence:{_completion.RequiredHandleForTests(goal.Id.Value).Attempt.AttemptId}",
            held.StableIdentity);
        return goal;
    }

    private void CompleteEvidence(Goal goal)
    {
        var handle = _completion.RequiredHandleForTests(goal.Id.Value);
        handle.CompleteForTests();
        Assert.True(File.Exists(handle.Attempt.ResultPath));
    }

    public void Dispose() => TryDeleteDirectory(_root);
}
