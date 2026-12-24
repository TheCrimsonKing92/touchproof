using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class ConductorContinuitySupervisorHandoffTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Xunit.Fact]
    public async Task StagingFailureAfterSelfRelaunchHandoffCarriesPendingRelaunchToRestartedLoop()
    {
        using var directory = new PreTesterReverseDependencySelectionFixture();
        var fixture = new SupervisorHandoffFixture();
        var original = new ConductorSelfRelaunchRequest("landed-goal", 7,
            ChangedFiles: ["src/Mcg.AgentOrchestrator.App/Landed.cs"]);
        PendingSelfRelaunchState? carried = null;
        BatchLoopSummary? restarted = null;
        string? restartedLog = null;
        var pendingAtLaunch = new List<bool>();
        var host = new SupervisorHandoffFixture.ScriptedHost(stopAtIndex: 2, holdAdoptedChild: false)
        {
            CreateExitArtifact = (request, index) =>
            {
                var launchState = PendingSelfRelaunchState.ReadLaunch(request.Arguments, request.ExitArtifactPath);
                pendingAtLaunch.Add(launchState is not null);
                if (index == 0)
                {
                    // The first child already spent a retry before it reached staging.
                    return new ConductorContinuityExitArtifact("self-relaunch-handoff", 7, 0, RestartRequested: true,
                        LandedGoals: 1, PendingSelfRelaunch: new(original, RetriesUsed: 1));
                }
                if (index != 1)
                    return new ConductorContinuityExitArtifact("stop-file", 1, 0, RestartRequested: false);

                carried = launchState;
                var loop = new ConductorBatchLoop(selfRelaunch: ConductorSelfRelaunch.CreateSupervisorDelegated(),
                    selfRelaunchEnabled: true, initialPendingSelfRelaunch: carried);
                restartedLog = AsyncLocalConsoleRouter.Capture(() => restarted = loop.Run(
                    new AgentOrchestratorKernel(), MakeDriver(), ConductorAutonomyPolicy.Conservative,
                    NoStopPath(), maxIterations: 4));
                return ConductorContinuityExitArtifactFactory.FromLoopSummary(restarted!, delegateSelfRelaunchToSupervisor: true);
            }
        };
        var stageCalls = 0;
        var supervisor = new ConductorContinuitySupervisor(host, fixture.Events,
            stageSuccessor: _ => ++stageCalls == 1
                ? throw new ConductorSelfRelaunchPreparationException("stage", "temporary staging failure")
                : fixture.BuildB,
            maxConsecutiveStagingFailures: 1,
            inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)],
            appendConductEvent: (_, _, detail) => fixture.ConductEvents.Add(detail),
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));

        var exit = await supervisor.RunAsync(["conduct", "--loop", "--max-duration", "60"],
            directory.Root, directory.Root, "default", "default");

        Assert.Equal(0, exit);
        Assert.Equal(2, stageCalls);
        Assert.Equal(3, host.Requests.Count);
        Assert.Equal([false, true, false], pendingAtLaunch);
        Assert.All(host.Requests, request => Assert.False(File.Exists(PendingSelfRelaunchState.LaunchPath(request.ExitArtifactPath))));
        Assert.NotNull(carried);
        Assert.True(carried.RetryScheduled);
        Assert.Equal(1, carried.RetriesUsed);
        Assert.Equal(original.GoalId, carried.Request.GoalId);
        Assert.Equal(original.Tick, carried.Request.Tick);
        Assert.Equal(original.ChangedFiles!.ToArray(), carried.Request.ChangedFiles!.ToArray());
        Assert.NotNull(restarted);
        Assert.Equal("self-relaunch-handoff", restarted.StopReason);
        Assert.Equal(0, restarted.LandedGoals);
        Assert.Equal(2, restarted.PendingSelfRelaunch?.RetriesUsed);
        Assert.Contains($"LOOP_RELAUNCH_REBUILD tick=0 goal={original.GoalId}", restartedLog, StringComparison.Ordinal);
        Assert.Contains(fixture.ConductEvents, line => line.StartsWith("LOOP_HANDOFF_FAILED ", StringComparison.Ordinal)
            && line.EndsWith("stagingDisabled=true", StringComparison.Ordinal));
        Assert.Contains(fixture.ConductEvents, line => line.StartsWith("LOOP_RELAUNCH_PENDING ", StringComparison.Ordinal)
            && line.EndsWith($"retry=2/{PendingSelfRelaunchState.MaxSelfRelaunchRetries}", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public async Task AdoptedBuildTransfersSupervisorRoleBeforeNextChildLaunch()
    {
        var fixture = new SupervisorHandoffFixture();

        var exit = await fixture.RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(2, fixture.Host.Requests.Count);
        Assert.Equal(["dotnet-test", fixture.BuildB.AppDllPath], fixture.Seam.Launches.Single().CommandPrefix);
        Assert.Equal(fixture.Seam.Successor, fixture.Seam.Owner);
        Assert.Contains(fixture.Events.Events, evt => evt.Operation == "supervisor-handoff" &&
            evt.Status == "completed" && evt.Detail.Contains("SUPERVISOR_HANDOFF", StringComparison.Ordinal));
        Assert.Contains(fixture.ConductEvents, evt => evt.StartsWith("SUPERVISOR_BUILD ", StringComparison.Ordinal) &&
            evt.Contains("\"commitSha\":\"commit-a\"", StringComparison.Ordinal) &&
            evt.Contains("\"runDir\":\"C:\\\\run-a\"", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public async Task CleanCheckpointCrossesSupervisorTransferAndReachesNextChild()
    {
        const string checkpoint = "window:token:digest";
        var incumbent = new SupervisorHandoffFixture();
        incumbent.Host.AdoptedChildCheckpoint = checkpoint;

        Assert.Equal(0, await incumbent.RunAsync());
        Assert.Equal(2, incumbent.Host.Requests.Count);
        var record = incumbent.Seam.ReadRecord("record.json");
        Assert.Null(record.ActiveChild);
        Assert.Equal(checkpoint, record.ResolverObservationHandoff);

        using var directory = new PreTesterReverseDependencySelectionFixture();
        var own = new ConductorSupervisorBuildIdentity(record.AdoptedBuild.CommitSha, record.AdoptedBuild.RunDirectory);
        var successor = new SupervisorHandoffFixture.FakeHandoffSeam(own) { IncomingRecordPath = "record.json" };
        successor.WriteRecord(record with { Incumbent = incumbent.Seam.Successor });
        var host = new SupervisorHandoffFixture.ScriptedHost(0, false)
        {
            OnRequest = request =>
            {
                Assert.Equal(successor.Self, successor.Owner);
                using var grant = JsonDocument.Parse(File.ReadAllText(request.ExitArtifactPath + ".resolver-launch"));
                Assert.Equal(successor.Self, grant.RootElement.GetProperty("Supervisor").Deserialize<ConductorSupervisorProcessIdentity>());
                Assert.Equal(checkpoint, grant.RootElement.GetProperty("Checkpoint").GetString());
            }
        };
        var supervisor = new ConductorContinuitySupervisor(host, new SupervisorHandoffFixture.RecordingEvents(),
            delay: (_, _) =>
            {
                successor.Acquire(own);
                return Task.CompletedTask;
            },
            supervisorHandoff: new(successor, own, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1)),
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));

        Assert.Equal(0, await supervisor.RunAsync(["conduct", "--loop"], directory.Root, directory.Root, "default", "default"));
        Assert.Contains(ConductorContinuitySupervisor.ResolverObservationHandoffPrefix + checkpoint,
            Assert.Single(host.Requests).Arguments);
    }

    [Xunit.Fact]
    public async Task SameRunDirectoryDoesNotLaunchAnotherSupervisor()
    {
        var fixture = new SupervisorHandoffFixture(ownRunDirectory: "C:\\run-b");

        var exit = await fixture.RunAsync();

        Assert.Equal(0, exit);
        Assert.Empty(fixture.Seam.Launches);
        Assert.Equal(3, fixture.Host.Requests.Count);
    }

    [Xunit.Fact]
    public async Task AdoptedChildRemainsRunningWhileSupervisorLeaseTransfers()
    {
        var fixture = new SupervisorHandoffFixture(holdAdoptedChild: true);
        var run = fixture.RunAsync();

        await fixture.Host.AdoptedChildStarted;
        await fixture.Seam.TransferObserved;
        Assert.Equal(fixture.Seam.Successor, fixture.Seam.Owner);
        Assert.False(run.IsCompleted);
        Assert.Equal(2, fixture.Host.Requests.Count);

        fixture.Host.ReleaseAdoptedChild();
        Assert.Equal(0, await run);
    }
}
