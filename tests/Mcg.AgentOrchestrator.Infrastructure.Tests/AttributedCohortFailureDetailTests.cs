using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using static AttributedFailureDeveloperRouteTests;

// Each test owns its temporary TRX files and in-memory kernel; no shared state.
public sealed class AttributedCohortFailureDetailTests
{
    [Fact]
    public void HistoricalRerunMessagesReachDeveloperRetry()
    {
        const string name = "Sample.WorkerTests.Fails(role: Planner)";
        const string expectedLine = "reproduced " + name + ": first failure line";
        var (kernel, first, second) = CohortGoals();
        RecordLegacyCohortFailure(kernel, second,
            $"cohort-attribution=combined-red cohort-partition=partition-1 reproduced={name}\n{expectedLine}");
        var failure = Assert.IsType<AttributedFailure>(
            AttributedFailureDeveloperRoute.ReadAcceptanceFailure(second.LatestAcceptanceFailure));
        Assert.Equal(new[] { name }, failure.FailingTests);
        Assert.Equal(expectedLine, failure.ReproductionDetail);
        Assert.True(kernel.RouteRecordedAcceptanceFailure(second.Id, "Attributed cohort failure recorded."));
        Assert.Equal(GoalStatus.AcceptanceFailed, second.Status);
        var harness = new RouteHarness(kernel);
        var driver = harness.Configure();
        driver.BeginTick(kernel, 1);
        // This test pins feedback content; hold timing is covered by AttributedFailureRoutingHoldTests.
        driver.AdvanceOnce(second, ConductorAutonomyPolicy.Permissive with
        {
            AutomaticRetryOperatorRoutingHoldSeconds = 0
        });

        var feedback = Assert.Single(MarkerRetries(second)).Message;
        Assert.Equal(second.Tasks.Single().Id, Assert.Single(harness.Dispatches));
        Assert.Equal(RetryCause.NewTestFinding, second.Tasks.Single().PendingRetryCause);
        Assert.Empty(harness.Escalations);
        Assert.Contains("failing_tests=" + name + Environment.NewLine, feedback);
        Assert.Contains(expectedLine, feedback);
        Assert.DoesNotContain("second line", feedback);
        Assert.DoesNotContain("unreproduced message", feedback);
        Assert.Empty(MarkerRetries(first));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void StoredDetailsParseWithoutReadingTrx(string separator)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = CompletedGoal(kernel);
        const string name = "Tests.M(role: Developer)";
        const string detail = "reproduced " + name + ": first message";
        RecordCohortFailure(kernel, goal, evidence:
            "cohort-attribution=combined-red cohort-partition=partition-1 reproduced=" + name + separator + detail);

        var failure = Assert.IsType<AttributedFailure>(
            AttributedFailureDeveloperRoute.ReadAcceptanceFailure(goal.LatestAcceptanceFailure));

        Assert.Equal(detail, failure.ReproductionDetail);
        Assert.Equal(new[] { name }, failure.FailingTests);
        var decision = AttributedFailureDeveloperRoute.Decide(goal, failure, Candidate);
        Assert.True(decision.IsRoute);
        Assert.Contains(detail, decision.Feedback);
    }
}
