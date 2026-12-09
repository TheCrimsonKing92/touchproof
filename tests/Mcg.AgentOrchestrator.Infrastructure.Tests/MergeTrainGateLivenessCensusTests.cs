using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: repository, receipts, and stable slots belong to this test's private root.
public sealed class MergeTrainGateLivenessCensusTests : AcceptanceCohortWorkflowTests
{
    [Fact]
    public async Task GroupedTrainCountsAsLiveWhileItsVerifierIsRunning()
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repo);
            var kernel = new AgentOrchestratorKernel();
            var goals = new[]
            {
                CreateCompletedGoal(kernel, "First liveness train member", repo),
                CreateCompletedGoal(kernel, "Second liveness train member", repo)
            };
            for (var index = 0; index < goals.Length; index++)
            {
                var goal = goals[index];
                const string criterion = "The full acceptance gate passes";
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective, [criterion],
                    VerificationClass.TestVerifiable, [], []) { AcceptanceGateOwnedAcceptanceCriteria = [criterion] });
                CreateWorktreeCandidate(repo, goal.Id,
                    $"tests/Mcg.AgentOrchestrator.Core.Tests/LivenessMember{index}.cs", $"member {index}");
            }

            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var cleanup = CreateIsolatedCleanupContext(repo).Hooks;
            var storageRoot = Assert.IsType<DotnetBuildStorageRoot>(cleanup.BuildStorageRoot);
            var verifier = new GatedVerifier(WritePassingTrx(repo, "liveness-green.trx"));
            var driver = new ConductorDriver(kernel, workspace, verifier,
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), cleanupHooks: cleanup);
            var groupedAttempts = new ConductorGroupedGateAttemptCoordinator(
                Path.Combine(workspace.OrchestratorDirectory, "grouped-gate-attempts"),
                launch: _ => new ConductorGroupedGateLaunchResult(Environment.ProcessId, null, null),
                isProcessAlive: pid => pid == Environment.ProcessId);
            driver.EnableOwnedGroupedGateAttempts(groupedAttempts);
            using var heartbeatOwner = GateHeartbeatOwner.Push(workspace.OrchestratorDirectory);
            using var workspaceLabels = AcceptanceWorkspaceIntegrityPreparer.PushIntegrityLabelerForTests(
                new GitWorkspaceLaunchFixture.Labeler());

            var selection = ProjectTrainSelection(driver, goals);
            var admitted = driver.RunMergeTrain(selection, goals, ConductorAutonomyPolicy.Permissive,
                runGateInBackground: true);
            Assert.True(admitted.Detail.Contains("outcome=inflight", StringComparison.Ordinal), admitted.Detail);
            var attempt = Assert.Single(groupedAttempts.ReadAll());
            Assert.Equal("train", attempt.Kind);
            Assert.Empty(CaptureHeartbeatOccupants(storageRoot, DateTimeOffset.UtcNow));

            var gate = Task.Run(() => driver.RunGroupedGateAttemptBody(attempt));
            string heartbeatPath;
            try
            {
                var enteredOrExited = Task.WhenAny(verifier.Entered.Task, gate);
                if (await WaitFor(enteredOrExited, "The grouped train verifier did not enter.") == gate)
                    await gate;
                Assert.True(verifier.Entered.Task.IsCompletedSuccessfully, "The grouped train exited before entering its verifier.");
                var slot = Assert.IsType<int>(await verifier.Entered.Task);

                var now = DateTimeOffset.UtcNow;
                var slotPath = GateHeartbeatArtifacts.GetStableSlotPath(slot, storageRoot);
                heartbeatPath = Path.ChangeExtension(slotPath, "train-occupancy.json");
                var occupants = CaptureHeartbeatOccupants(storageRoot, now);
                if (occupants.Count != 1)
                {
                    var snapshot = GateHeartbeatArtifacts.TryReadSnapshot(heartbeatPath);
                    Assert.Fail($"Expected one live train while its verifier was running, found {occupants.Count}. " +
                        $"Slot heartbeat path: {heartbeatPath}, exists: {File.Exists(heartbeatPath)}, " +
                        $"decoded: {snapshot is not null}, state: {snapshot?.State}, " +
                        $"pid: {snapshot?.ProcessId}, expected pid: {Environment.ProcessId}, " +
                        $"last observed: {snapshot?.LastObservedAt:O}, census time: {now:O}.");
                }
                var occupant = occupants[0];
                Assert.True(occupant.CountsAsAcceptanceOccupant);
                Assert.Equal(GateHeartbeatRunClass.Acceptance, occupant.RunClass);
                Assert.Equal(slot, occupant.SlotIndex);
                Assert.Equal(Environment.ProcessId, occupant.ProcessId);
                Assert.Contains(attempt.Members, member => member.GoalId == occupant.GoalId);
                Assert.Equal(ConductorDriver.TrainGateRunIdentity(attempt.Members.Select(member => member.GoalId)), occupant.RunId);
                Assert.Equal(heartbeatPath, occupant.SourcePath);

                using var sampling = ActivationAdmissionAccumulator.Begin(emit: true);
                var accumulator = Assert.IsType<ActivationAdmissionAccumulator>(ActivationAdmissionAccumulator.Current.Value);
                var slotOwners = ActivationAdmissionSlotOwnerSource.Read(workspace.OrchestratorDirectory,
                    classifyOwner: _ => SpawnTrackedProcessStatus.LiveMatch);
                Assert.Equal(attempt.AttemptId, Assert.Single(slotOwners).Identity.Id);
                var capacity = driver.GetActiveAcceptanceCohortCapacity();
                Assert.Equal(1, capacity.ActiveRootCount);
                var census = ConductorBatchLoop.BuildLiveAcceptanceCensus([], new HashSet<string>(), capacity, occupants);
                var tally = ActivationAdmissionPreparingAttemptCensus.Evaluate([], occupants, now,
                    _ => SpawnTrackedProcessStatus.LiveMatch, slotOwners);
                accumulator.RecordCensus(census.OccupiedCount, tally);
                var sample = accumulator.Take(tick: 1);
                Assert.Equal(1, sample.Occupied);
                Assert.Equal(1, sample.LiveGates);
                Assert.Equal(0, sample.PreparingAttempts);
            }
            finally
            {
                verifier.Release.TrySetResult();
                await WaitFor(gate, "The grouped train gate did not finish after releasing its verifier.");
            }

            Assert.Equal("passed", (await gate)?.Verdict);
            Assert.False(File.Exists(heartbeatPath));
            Assert.Empty(CaptureHeartbeatOccupants(storageRoot, DateTimeOffset.UtcNow));
        }
        finally { DeleteDirectory(repo); }
    }

    private static IReadOnlyList<GateLoadContextProbe.LiveGateOccupant> CaptureHeartbeatOccupants(
        DotnetBuildStorageRoot storageRoot, DateTimeOffset observedAt)
    {
        // Replace the assembly's empty probe only for this census read.
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() =>
            GateLoadContextProbe.ReadLiveGateOccupants(storageRoot, observedAt));
        return GateLoadContextProbe.CaptureLiveGateOccupants(storageRoot, observedAt);
    }

    private static async Task<T> WaitFor<T>(Task<T> task, string failure)
    {
        try { return await task.WaitAsync(TimeSpan.FromSeconds(60)); }
        catch (TimeoutException ex) { throw new TimeoutException(failure, ex); }
    }

    private sealed class GatedVerifier(string resultPath) : IGoalAcceptanceVerifier
    {
        internal TaskCompletionSource<int?> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner)
        {
            Entered.SetResult(stableSlotIndex);
            await Release.Task.ConfigureAwait(false);
            return new(true, false, 0, null, TestResultPaths: [resultPath]);
        }

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false) =>
            throw new NotSupportedException("The grouped train runs the full gate.");
    }
}
