using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorStartupSweepReleaseTests : CliCommandTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_ReleasesSweepOnlyGoalsAndPreservesResolution(bool mirrorDue)
    {
        var root = CreateAcceptanceRepository();
        try
        {
            using var fixture = new ProviderHoldSeedFixture();
            await fixture.PopulateResetCaseAsync(legacyArchive: null);
            var sourceId = new GoalId(ProviderHoldSeedFixture.Id(799));
            var markerId = new GoalId(ProviderHoldSeedFixture.Id(805));
            var finishedIds = new[] { sourceId, markerId };
            var workspace = OrchestratorWorkspace.ForDirectory(root) with { SqliteStatePath = fixture.Database };
            var token = TestContext.Current.CancellationToken;
            var active = new AgentOrchestratorKernel();
            var activeId = active.CreateGoal("Loop working goal",
                [new TaskSpec(TaskId.New(), "Loop task", AgentRole.Developer)]).Id;
            active.ActivateGoal(activeId, AgentCatalog.Default().Agents);
            await fixture.Repository.SaveGoalSnapshotsAsync([active.ExportGoalSnapshot(activeId)], token);

            if (mirrorDue)
            {
                RunGit(root, "remote", "add", "mirror", Path.Combine(root, "missing-mirror.git"));
                Directory.CreateDirectory(Path.Combine(root, "config"));
                File.WriteAllText(RemoteGitMirror.ConfigPath(root), """
                    { "enabled": true, "remotes": ["mirror"],
                      "push": { "main": true, "goalBranch": false, "tags": false } }
                    """);
                var storedSource = await fixture.Repository.LoadGoalsAsync([sourceId], token);
                RemoteGitMirror.EnqueueAfterLanding(root, storedSource.GetGoal(sourceId));
                Assert.Equal(RemoteMirrorEntryStatus.Pending, Assert.Single(RemoteGitMirror.ReadState(root).Entries).Status);
            }

            AgentOrchestratorKernel LoadLoopKernel() => CliPersistentStateRunner.LoadConductLoopKernel(
                fixture.Repository, executionDirectory: root);
            var startup = LoadLoopKernel();
            Assert.Equal(activeId, Assert.Single(startup.Goals).Id);
            var baseline = new ProviderHoldHistory();
            baseline.Replace((await fixture.Repository.LoadGoalsAsync(finishedIds, token)).Goals);
            Assert.Equal(finishedIds, baseline.Retained.Select(goal => goal.Id));

            WeakReference<Goal>[] observed = [];
            bool? releasedAtSeedStart = null;
            var heartbeat = new ConductorStartupHeartbeat(line =>
            {
                if (!mirrorDue && releasedAtSeedStart is null &&
                    line.StartsWith("STARTUP_PROGRESS phase=" + ProviderHoldHistoryStartupSeed.PhaseName + " ",
                        StringComparison.Ordinal))
                    releasedAtSeedStart = observed.Length == finishedIds.Length && CollectAndCheck(observed);
            }, () => ProviderHoldSeedFixture.At, Task.Delay);
            var (loop, sweep) = CliPersistentStateRunner.RunConductStartupSweep(
                ["conduct", "--loop"], fixture.Repository, workspace, startup, null,
                CreateIsolatedCleanupContext(workspace), LoadLoopKernel, _ => { }, heartbeat,
                kernel => observed = ObserveFinishedGoals(kernel, finishedIds));

            Assert.Equal(finishedIds.Length, observed.Length);
            var result = Assert.IsType<TerminalGoalSweepResult>(sweep);
            Assert.All(finishedIds, id => Assert.Contains(id, result.ExplicitlySweptGoalIds));
            if (mirrorDue)
            {
                await WaitForMirrorAndCollection(root, observed, token);
                var mirrored = Assert.Single(RemoteGitMirror.ReadState(root).Entries);
                Assert.Equal(sourceId.Value, mirrored.GoalId);
                Assert.Equal(RemoteMirrorEntryStatus.Deferred, mirrored.Status);
                Assert.Equal(1, mirrored.Attempts);
            }
            else
            {
                Assert.True(releasedAtSeedStart, "Sweep-only goals must be collectable when provider history seeding starts.");
            }

            Assert.NotSame(startup.GetGoal(activeId), loop.GetGoal(activeId));
            Assert.Equal(activeId, Assert.Single(loop.Goals).Id);
            Assert.Equal(finishedIds, loop.ProviderHoldHistory.Retained.Select(goal => goal.Id));
            Assert.Equal(finishedIds.Append(activeId).OrderBy(id => id.Value, StringComparer.Ordinal),
                loop.ProviderHoldScope.Select(goal => goal.Id).OrderBy(id => id.Value, StringComparer.Ordinal));
            var now = ProviderHoldSeedFixture.At.AddDays(2);
            Assert.Equal(ProviderUsageHoldView.Read(baseline.Scope(startup.Goals), now),
                ProviderUsageHoldView.Read(loop.ProviderHoldScope, now));
        }
        finally { CleanupAcceptanceRepository(root, null); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<Goal>[] ObserveFinishedGoals(
        AgentOrchestratorKernel sweep, IReadOnlyList<GoalId> ids) =>
        ids.Select(id =>
        {
            var goal = sweep.GetGoal(id);
            Assert.True(goal.IsTerminal);
            Assert.False(goal.IsMetadataOnly);
            return new WeakReference<Goal>(goal);
        }).ToArray();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CollectAndCheck(IReadOnlyList<WeakReference<Goal>> goals)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return goals.All(goal => !goal.TryGetTarget(out _));
    }

    private static async Task WaitForMirrorAndCollection(
        string root, WeakReference<Goal>[] goals, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (RemoteGitMirror.ReadState(root).Entries.Single().Status == RemoteMirrorEntryStatus.Pending ||
                   !CollectAndCheck(goals))
                await Task.Delay(20, deadline.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Waiting for remote mirror processing to release the sweep-only goals.", exception);
        }
    }
}
