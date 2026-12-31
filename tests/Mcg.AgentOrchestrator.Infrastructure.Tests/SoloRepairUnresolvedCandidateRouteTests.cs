using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Attribution = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionEvent;

// Parallel-safe: the fixture owns its repository, kernel, clock and repair database.
public sealed class SoloRepairUnresolvedCandidateRouteTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void InconclusiveFocusedResultRoutesOnceOrExplainsTheOperatorHold(bool committed, bool deadlineOnly)
    {
        using var fixture = new SoloAttributedFailureRouteFixture(committed: committed);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var kernel = fixture.Kernel;
        var goal = fixture.Goal;
        var candidate = fixture.Context.CandidateSha;
        var main = fixture.Context.MainSha;
        var finding = SoloRepairReplaySupport.Finding() with
        {
            Candidate = candidate, Main = main, Baseline = main, Inherited = false,
            Identity = SoloAttributedFailureRouteFixture.First, Project = SoloAttributedFailureRouteFixture.Project,
            Request = $"{SoloAttributedFailureRouteFixture.Project}: FullyQualifiedName~{SoloAttributedFailureRouteFixture.First}",
            Proof = null, Reason = "Focused attribution required"
        };
        kernel.RecordAcceptanceFailure(goal.Id, [finding.Check], candidate, main, attemptId: finding.Attempt);
        Assert.True(kernel.RouteRecordedAcceptanceFailure(goal.Id, "Unresolved solo acceptance failure."));
        Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);

        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        store.Retain(goal.Id.Value, [finding]);
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        var key = SoloBaselineRepairStore.AttributionFindingKey(finding);
        var previous = new SoloRepairAttributionPair(goal.Id.Value, key, deadlineOnly ? candidate : new string('1', 40), main);
        var wait = new Attribution.WaitObserved(previous, Guid.NewGuid(), "Waiting for focused attribution.");
        Assert.Equal(SoloRepairAttributionState.AttributionWaiting,
            SoloBaselineRepairTransitions.Apply(store, wait, clock).State);
        clock.Advance(SoloBaselineRepairTransitions.AttributionBudget);
        Assert.Equal(SoloRepairAttributionState.AttributionEscalated,
            SoloBaselineRepairTransitions.Apply(store, wait with { Tick = Guid.NewGuid() }, clock).State);

        var request = SoloBaselineRepairStore.AttributionKey(goal.Id.Value, finding, candidate, main);
        var detail = SoloBaselineRepairStore.CandidateDidNotConfirm(candidate, "The focused test did not execute.");
        Assert.True(store.TryClaimCheck(request));
        store.CompleteCheck(request, new("unresolved", detail, []));

        var feedback = new List<string>();
        var handler = new SoloAcceptanceFailureHandler(() => kernel, (_, _, _, _, _, _) => throw new InvalidOperationException(),
            () => clock.GetUtcNow(), _ => fixture.Context, kernel.RecordCriterionRetryFeedback,
            (target, prefix, policy, route) =>
            {
                Assert.Equal(target.Tasks.Single().Id, route.DeveloperTaskId);
                feedback.Add(route.Feedback!);
                kernel.RetryTaskAutomatically(target.Id, route.DeveloperTaskId!, route.Feedback!, RetryCause.NewTestFinding);
                return new(target.Id.Value, prefix, policy.Name,
                    new ConductorAdvanceOutcome.Executed(GoalLifecycleState.AcceptanceFailed, "Developer"));
            }, (_, _, _) => throw new InvalidOperationException());
        var coordinator = new SoloBaselineRepairCoordinator(workspace, kernel, fixture.CreateVerifier(fixture.Repo),
            _ => new(candidate, main), _ => fixture.Context, () => handler, _ => GoalLifecycleFacts.None,
            (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException(), clock: clock,
            readTestSources: (_, _) => SoloRepairTestSourceScan.Unknown("No source inventory in this fixture."),
            checkMainMergeBase: (_, _, _) => true);

        ConductorAdvanceResult Tick() => Assert.IsType<ConductorAdvanceResult>(
            coordinator.TryAdvance(goal, "solo", ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid()));

        var first = Tick();
        var escalation = SoloBaselineRepairTransitions.ReadAttribution(store, new(goal.Id.Value, key, candidate, main));
        Assert.Equal(SoloRepairAttributionState.AttributionEscalated, escalation.State);
        if (deadlineOnly)
        {
            SoloRepairWorkflowTests.AssertHold(first, SoloHoldReasons.RepairEvidenceRequired, "operator");
            Assert.Contains($"{SoloBaselineRepairTransitions.AttributionBudgetMinutes}-minute deadline", escalation.Detail);
            Assert.Empty(feedback);
            return;
        }

        Assert.Contains("inconclusive focused result", escalation.Detail);
        if (!committed)
        {
            SoloRepairWorkflowTests.AssertHold(first, SoloHoldReasons.RepairEvidenceRequired, "operator");
            var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(first.Outcome);
            Assert.Contains(escalation.Detail!, hold.Reason);
            Assert.Contains(SoloHoldReasons.NoCommittedDeveloper, hold.Reason);
            Assert.Empty(feedback);
            return;
        }

        Assert.IsType<ConductorAdvanceOutcome.Executed>(first.Outcome);
        var message = Assert.Single(feedback);
        Assert.Contains($"failing_tests={finding.Identity}{Environment.NewLine}", message);
        Assert.Contains("Original acceptance failure " + finding.Attempt, message);
        Assert.Contains(detail, message);
        SoloRepairWorkflowTests.AssertHold(Tick(), SoloHoldReasons.RepairEvidenceRequired, "operator");
        Assert.Equal(message, Assert.Single(feedback));
        var retry = Assert.Single(AttributedFailureDeveloperRouteTests.MarkerRetries(goal));
        Assert.Contains(detail, retry.Message);
    }
}
