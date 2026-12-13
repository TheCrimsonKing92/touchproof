using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each arm owns a repository copy, databases, and coordinators with fake process launchers.
public sealed class CohortLegacyRowsTrainAdmissionParityTests(CohortCandidateTemplate template)
    : AcceptanceCohortWorkflowBackgroundSupport, IClassFixture<CohortCandidateTemplate>
{
    [Fact]
    public void LegacyCohortRows_DoNotChangeTrainAdmission()
    {
        var empty = RunTick();
        var baseline = Assert.Single(empty.Trains);
        Assert.Equal("train", baseline.Kind);
        Assert.Equal(2, baseline.Members.Count);
        Assert.Empty(empty.SoloStarts);
        Assert.Empty(empty.TrainSkipsAndDeclines);

        var seeded = RunTick(baseline.Members);
        Assert.Equal(empty.TrainSkipsAndDeclines, seeded.TrainSkipsAndDeclines);
        Assert.Equal(empty.SoloStarts, seeded.SoloStarts);

        var historical = Assert.Single(seeded.Trains);
        Assert.Equal(baseline.Kind, historical.Kind);
        Assert.Equal(baseline.Members.Select(member => (member.GoalId, member.CandidateRevision)),
            historical.Members.Select(member => (member.GoalId, member.CandidateRevision)));
    }

    private Admission RunTick(IReadOnlyList<ConductorGroupedGateMember>? historicalOrder = null)
    {
        var copy = CopyLongTrainCandidates(template);
        try
        {
            return RunTick(copy, historicalOrder);
        }
        finally
        {
            DeleteDirectory(copy.Repo);
        }
    }

    private static Admission RunTick(
        CohortCandidateTemplate.PreparedRepository copy, IReadOnlyList<ConductorGroupedGateMember>? historicalOrder)
    {
        var kernel = new AgentOrchestratorKernel();
        var first = CompleteGoal(0, "Oldest train member");
        var second = CompleteGoal(1, "Train peer");
        MergeTrainAdmissionTestContext.Refine(kernel, first, second);
        var workspace = OrchestratorWorkspace.ForDirectory(copy.Repo);
        var trains = new List<ConductorGroupedGateAttempt>();
        var soloStarts = new List<string>();
        const int trainPid = 91321;
        var grouped = new ConductorGroupedGateAttemptCoordinator(
            Path.Combine(workspace.OrchestratorDirectory, "grouped-gate-attempts"),
            launch: attempt =>
            {
                trains.Add(attempt);
                return new(trainPid, DateTimeOffset.UnixEpoch, null);
            },
            isProcessAlive: pid => pid == trainPid,
            stop: _ => throw new InvalidOperationException("Unexpected train holder stop."));
        var solo = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
            workspace.IntegrationBranch,
            isProcessAlive: _ => true,
            launchOwnedProcess: pending =>
            {
                soloStarts.Add(pending.Attempt.GoalId);
                return new(91322);
            },
            acquireStableSlotLease: (_, _) => null);
        var driver = new ConductorDriver(kernel, workspace, new SequenceAcceptanceVerifier([]),
            AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(),
            cleanupHooks: CreateIsolatedCleanupContext(copy.Repo).Hooks, parallelAcceptanceAttemptCoordinator: solo);
        driver.EnableOwnedGroupedGateAttempts(grouped);

        var policy = ConductorAutonomyPolicy.Permissive with { AcceptanceCohortGatherWindowSeconds = 0 };
        var projected = new[] { first, second }.ToDictionary(goal => goal.Id.Value, goal =>
            Assert.IsType<GateReadyCandidateProjectionResult.Ready>(driver.ProjectGateReadyCandidate(goal, policy)).Projection);
        Assert.Equal(copy.Revisions, new[] { projected[first.Id.Value].CandidateRevision, projected[second.Id.Value].CandidateRevision });

        var store = new CohortAcceptanceStore(Path.Combine(workspace.OrchestratorDirectory, "cohort-acceptance.db"));
        if (historicalOrder is not null)
        {
            var leader = projected[historicalOrder[0].GoalId];
            var peer = projected[historicalOrder[1].GoalId];
            CohortLegacyRowSeedFixture.SeedAdmissionRows(store, leader, peer);
        }

        using var census = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
        AdmissionFactsTestData.Warm(driver, kernel);
        BatchTickSummary? tick = null;
        new ConductorBatchLoop().Run(kernel, driver, policy, Path.Combine(copy.Repo, "stop-does-not-exist"),
            maxIterations: 1, onTick: summary => tick = summary, persistGoalTick: (_, _) => { });

        Assert.NotNull(tick);
        var skipsAndDeclines = tick.ProgressLines!.Where(line =>
            line.Contains("result=train-skipped", StringComparison.Ordinal) ||
            line.Contains("result=train-declined", StringComparison.Ordinal)).ToArray();
        return new(trains.ToArray(), soloStarts.ToArray(), skipsAndDeclines);

        Goal CompleteGoal(int index, string objective)
        {
            var taskId = TaskId.New();
            var goal = kernel.CreateGoal(copy.GoalIds[index], objective, [new(taskId, "Implement", AgentRole.Developer)]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            kernel.RecordTaskVerification(goal.Id, taskId, ManualVerificationRecorder.Create(
                true, "Passed.", copy.Repo, new DateTimeOffset(2026, 12, 12, 0, 0, index, TimeSpan.Zero)));
            Assert.Equal(GoalStatus.Verified, goal.Status);
            return goal;
        }
    }

    private sealed record Admission(ConductorGroupedGateAttempt[] Trains, string[] SoloStarts, string[] TrainSkipsAndDeclines);
}
