using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.Tests.LandingExecutorTestsDenylistOwnerHold;

// Parallel-safe: each case owns its repository, build storage, stores and in-process gate.
public sealed class CohortReplayAndLandingRetirementTests : AcceptanceCohortWorkflowTests
{
    [Fact]
    public void PassedCohortReceipt_IsIgnoredAndBothMembersReachTrainSelection()
    {
        using var scenario = new PassedCohortReceiptScenarioFixture(protectedMemberIndex: null);
        using var capacity = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
        var background = new BackgroundGateStartHarness();
        background.Inline(scenario.Driver);
        Assert.True(scenario.Driver.MergeTrainsEnabled);
        Assert.All(scenario.Goals, goal => Assert.Equal(GoalStatus.Verified, goal.Status));
        var main = RunGitOutput(scenario.Repo, "rev-parse", "main").Trim();
        Assert.Equal(main, scenario.Receipt.Identity.ObservedMainRevision);

        var progress = scenario.Tick();

        Assert.Equal(main, RunGitOutput(scenario.Repo, "rev-parse", "main").Trim());
        Assert.All(scenario.Goals, goal =>
        {
            Assert.Empty(scenario.Store.ReadFinalizedLandingsForGoal(goal.Id));
            AssertNoLanded(scenario.Workspace, goal.Id);
        });
        Assert.DoesNotContain(progress, line =>
            line.StartsWith("ACCEPTANCE_COHORT ", StringComparison.Ordinal) ||
            line.StartsWith("COHORT_APPROVAL_OVERLAP ", StringComparison.Ordinal) ||
            line.StartsWith("COHORT_RECEIPT_RELEASED ", StringComparison.Ordinal) ||
            line.StartsWith("COHORT_RECEIPT_APPROVAL_OBSERVATION_FAILED ", StringComparison.Ordinal) ||
            line.Contains("PassedCohortReceiptApprovalHeld", StringComparison.Ordinal));
        var train = Assert.Single(progress.Where(line => line.StartsWith("ACCEPTANCE_TRAIN ", StringComparison.Ordinal)));
        var members = Assert.Single(train.Split(' '), field => field.StartsWith("members=", StringComparison.Ordinal));
        Assert.Equal(scenario.Goals.Select(goal => goal.Id.Value[..8]).Order(StringComparer.Ordinal),
            members["members=".Length..].Split(',').Order(StringComparer.Ordinal));
    }

    [Fact]
    public void PassedMergeTrainReceipt_StillLandsMembersBeforeTrainSelection()
    {
        using var scenario = new PassedCohortReceiptScenarioFixture(protectedMemberIndex: null);
        using var capacity = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
        var background = new BackgroundGateStartHarness();
        background.Inline(scenario.Driver);
        var store = new MergeTrainAcceptanceStore(
            Path.Combine(scenario.Workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
        var start = scenario.Driver.RunMergeTrain(ProjectTrainSelection(scenario.Driver, scenario.Goals), scenario.Goals,
            ConductorAutonomyPolicy.Permissive, runGateInBackground: true);
        Assert.Contains("outcome=inflight", start.Detail, StringComparison.Ordinal);
        var receipt = Assert.Single(store.ReadPassedReceiptsForGoal(scenario.Goals[0].Id));
        Assert.All(scenario.Goals, goal =>
        {
            Assert.Equal(GoalStatus.Verified, goal.Status);
            Assert.Empty(store.ReadFinalizedLandingsForGoal(goal.Id));
        });
        var receiptStepObserved = false;
        var loop = new ConductorBatchLoop().WithStepProbe(step =>
        {
            if (step != "prep-train-receipts") return;
            receiptStepObserved = true;
            Assert.Contains(receipt.Identity.Value, store.ReadFinalizedLandingTrainIds());
            Assert.All(scenario.Goals, goal => Assert.Single(store.ReadFinalizedLandingsForGoal(goal.Id)));
        });

        var progress = scenario.Tick(loop: loop);

        Assert.True(receiptStepObserved);
        var landing = Assert.Single(progress.Where(line => line.StartsWith("ACCEPTANCE_TRAIN ", StringComparison.Ordinal)));
        Assert.Contains("outcome=passed", landing, StringComparison.Ordinal);
        Assert.Contains($"receipt={receipt.ReceiptId}", landing, StringComparison.Ordinal);
        Assert.All(scenario.Goals, goal =>
        {
            Assert.Equal(GoalStatus.Completed, scenario.Kernel.GetGoal(goal.Id).Status);
            Assert.Empty(scenario.Store.ReadFinalizedLandingsForGoal(goal.Id));
        });
        Assert.Equal(1, background.StartCount);
        Assert.Equal(1, scenario.Verifier.RunCount);
    }
}
