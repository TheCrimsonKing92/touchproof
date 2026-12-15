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

internal sealed class SupervisorHandoffFixture
{
    internal readonly ConductorPreparedSuccessor BuildB = new(
        "C:\\run-b", "C:\\run-b\\Mcg.AgentOrchestrator.App.dll",
        "commit-b", "commit-b", "self-check=true");
    private readonly AdvancingClock _clock = new();
    private readonly string _ownRunDirectory;
    private int _stageCalls;

    internal SupervisorHandoffFixture(string ownRunDirectory = "C:\\run-a", int stopAtIndex = 2,
        bool holdAdoptedChild = false, bool inbound = false)
    {
        _ownRunDirectory = ownRunDirectory;
        Seam = new FakeHandoffSeam(new ConductorSupervisorBuildIdentity("commit-a", ownRunDirectory));
        if (inbound) Seam.PrepareInbound(ownRunDirectory);
        Host = new ScriptedHost(stopAtIndex, holdAdoptedChild);
    }

    internal FakeHandoffSeam Seam { get; }
    internal ScriptedHost Host { get; }
    internal RecordingEvents Events { get; } = new();
    internal List<string> ConductEvents { get; } = [];
    internal Action<ProtectedProcessIdentity>? BindProtectedIdentity { get; set; }

    internal Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var supervisor = new ConductorContinuitySupervisor(Host, Events,
            timeProvider: _clock,
            delay: (duration, _) =>
            {
                _clock.Advance(duration);
                if (Seam.IncomingRecordPath is not null)
                    Seam.Acquire(new ConductorSupervisorBuildIdentity("commit-a", _ownRunDirectory));
                return Task.CompletedTask;
            },
            inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)],
            stageSuccessor: _ => ++_stageCalls == 1 ? BuildB : BuildAfterB(_stageCalls),
            appendConductEvent: (_, _, detail) => ConductEvents.Add(detail),
            dotnetPath: "dotnet-test",
            supervisorHandoff: new ConductorSupervisorHandoffOptions(Seam,
                new ConductorSupervisorBuildIdentity("commit-a", _ownRunDirectory),
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1)),
            bindProtectedIdentity: BindProtectedIdentity,
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));
        return supervisor.RunAsync(["conduct", "--loop", "--max-duration", "60"],
            "C:\\repo", Path.Combine(Path.GetTempPath(), $"mcg-handoff-{Guid.NewGuid():N}"),
            "default", "default", cancellationToken: cancellationToken);
    }

    private static ConductorPreparedSuccessor BuildAfterB(int stageNumber)
    {
        var letter = (char)('a' + stageNumber);
        var runDirectory = $"C:\\run-{letter}";
        return new ConductorPreparedSuccessor(runDirectory,
            Path.Combine(runDirectory, "Mcg.AgentOrchestrator.App.dll"),
            $"commit-{letter}", $"commit-{letter}", "self-check=true");
    }

    internal sealed class ScriptedHost(int stopAtIndex, bool holdAdoptedChild) : IConductorSupervisorProcessHost
    {
        internal List<ConductorSupervisorProcessRequest> Requests { get; } = [];
        private readonly TaskCompletionSource _adoptedChildStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseAdoptedChild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task AdoptedChildStarted => _adoptedChildStarted.Task;
        internal string? AdoptedChildCheckpoint { get; set; }
        internal Action<ConductorSupervisorProcessRequest>? OnRequest { get; init; }
        internal Func<ConductorSupervisorProcessRequest, int, ConductorContinuityExitArtifact>? CreateExitArtifact { get; init; }
        internal void ReleaseAdoptedChild() => _releaseAdoptedChild.TrySetResult();

        public async Task<ConductorSupervisorProcessResult> RunAsync(
            ConductorSupervisorProcessRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var index = Requests.Count;
            Requests.Add(request);
            OnRequest?.Invoke(request);
            request.OnProcessStarted?.Invoke(500 + index);
            if (index > 0)
            {
                request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                request.OnStandardOutputLine("LOOP_START tick=0");
                for (var tick = 1; tick <= 3; tick++)
                    request.OnStandardOutputLine($"TICK_END tick={tick} activation=true");
            }
            if (holdAdoptedChild && index == 1)
            {
                _adoptedChildStarted.TrySetResult();
                await _releaseAdoptedChild.Task.WaitAsync(cancellationToken);
            }
            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, CreateExitArtifact?.Invoke(request, index) ??
                new ConductorContinuityExitArtifact(index == stopAtIndex ? "stop-file" : "max-duration",
                    3, 1, RestartRequested: index != stopAtIndex,
                    ResolverObservationHandoff: index == 1 ? AdoptedChildCheckpoint : null));
            return new ConductorSupervisorProcessResult(0, 500 + index);
        }
    }

    internal sealed class AdvancingClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 9, 26, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan duration) => _now += duration;
    }

    internal sealed class FakeHandoffSeam(ConductorSupervisorBuildIdentity ownBuild)
        : IConductorSupervisorHandoffSeam
    {
        internal readonly ConductorSupervisorProcessIdentity Successor =
            new(900, new DateTimeOffset(2026, 9, 26, 0, 1, 0, TimeSpan.Zero));
        private readonly TaskCompletionSource _transferObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task TransferObserved => _transferObserved.Task;
        private ConductorSupervisorHandoffRecord? _record;
        internal bool ThrowOnLaunch { get; set; }
        internal bool SuppressReadiness { get; set; }
        internal Func<ConductorSupervisorReadyRecord, ConductorSupervisorReadyRecord>? TransformReady { get; set; }
        internal Action? BeforeReadReady { get; set; }
        internal int Transfers { get; private set; }
        internal int ReadinessPublications { get; private set; }
        internal ConductorSupervisorProcessResult? InheritedChildResult { get; set; }
        internal bool InheritedChildMissingBeforeAttach { get; set; }
        internal bool InheritedChildWaitForCancellation { get; set; }
        internal int InheritedChildObservations { get; private set; }
        internal List<ConductLoopLaunchRequest> Launches { get; } = [];
        internal List<ConductorSupervisorProcessIdentity> Stopped { get; } = [];
        internal ConductorSupervisorProcessIdentity? Owner { get; private set; }
        public string? IncomingRecordPath { get; set; }
        public ConductorSupervisorProcessIdentity Self { get; } =
            new(800, new DateTimeOffset(2026, 9, 26, 0, 0, 0, TimeSpan.Zero));

        internal void PrepareInbound(string runDirectory)
        {
            IncomingRecordPath = "inbound.json";
            Owner = new ConductorSupervisorProcessIdentity(700,
                new DateTimeOffset(2026, 9, 25, 0, 0, 0, TimeSpan.Zero));
            _record = new ConductorSupervisorHandoffRecord(
                "test-token", new ConductorSupervisorProcessIdentity(700,
                    new DateTimeOffset(2026, 9, 25, 0, 0, 0, TimeSpan.Zero)),
                new ConductorSupervisorBuildIdentity("commit-prior", runDirectory),
                new ConductorSupervisorBuildSnapshot("commit-a", runDirectory,
                    Path.Combine(runDirectory, "Mcg.AgentOrchestrator.App.dll")),
                null, 0, null, 0, "ready.json");
        }

        public void Acquire(ConductorSupervisorBuildIdentity build)
        {
            Assert.Equal(ownBuild, build);
            Owner = Self;
        }
        public bool IsOwner(ConductorSupervisorProcessIdentity process) => Owner == process;
        public void Transfer(ConductorSupervisorProcessIdentity from,
            ConductorSupervisorProcessIdentity to, ConductorSupervisorBuildIdentity build)
        {
            Assert.Equal(Self, from);
            Assert.Equal(Successor, to);
            Assert.Equal(from, Owner);
            Owner = to;
            Transfers++;
            _transferObserved.TrySetResult();
        }
        public string WriteRecord(ConductorSupervisorHandoffRecord record)
        {
            _record = record;
            Owner ??= record.Incumbent;
            return "record.json";
        }
        public ConductorSupervisorHandoffRecord ReadRecord(string path) =>
            _record ?? throw new InvalidOperationException("No handoff record.");
        public void WriteReady(string path, ConductorSupervisorReadyRecord ready) => ReadinessPublications++;
        public ConductorSupervisorReadyRecord? ReadReady(string path)
        {
            BeforeReadReady?.Invoke();
            if (SuppressReadiness || _record is null) return null;
            var ready = new ConductorSupervisorReadyRecord(_record.Token, Successor,
                new ConductorSupervisorBuildIdentity(_record.AdoptedBuild.CommitSha,
                    _record.AdoptedBuild.RunDirectory));
            return TransformReady?.Invoke(ready) ?? ready;
        }
        public ConductLoopLaunchResult Launch(ConductLoopLaunchRequest request)
        {
            Launches.Add(request);
            if (ThrowOnLaunch) throw new InvalidOperationException("launch failed");
            return new ConductLoopLaunchResult(Successor.ProcessId, request.StdoutPath, request.StderrPath,
                StartedAt: Successor.StartedAt);
        }
        public bool IsAlive(ConductorSupervisorProcessIdentity process) =>
            !(InheritedChildMissingBeforeAttach && process.ProcessId == 901);
        public bool IsRunning(int processId) => true;
        public ConductorSupervisorProcessIdentity Identify(int processId) =>
            new(processId, new DateTimeOffset(2026, 9, 26, 0, 0, 0, TimeSpan.Zero));
        public async Task<ConductorSupervisorProcessResult> ObserveChildAsync(
            ConductorSupervisorActiveChild child, CancellationToken cancellationToken)
        {
            InheritedChildObservations++;
            if (InheritedChildMissingBeforeAttach)
                throw new InvalidOperationException("Adopted child identity changed before attachment.");
            if (InheritedChildWaitForCancellation)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new ConductorSupervisorProcessResult(-1, child.Process.ProcessId,
                        TerminationConfirmed: true);
                }
            }
            return InheritedChildResult ??
                throw new NotSupportedException("No active child in this fixture.");
        }
        public void StopPending(ConductorSupervisorProcessIdentity identity) => Stopped.Add(identity);
    }

    internal sealed class RecordingEvents : IRunEventStore
    {
        internal List<RunEventAppend> Events { get; } = [];
        public Task<RunEventRecord> AppendAsync(RunEventAppend evt,
            CancellationToken cancellationToken = default)
        {
            Events.Add(evt);
            return Task.FromResult(new RunEventRecord(Events.Count,
                evt.EventId ?? Guid.NewGuid().ToString("N"), evt.OccurredAt ?? DateTimeOffset.MinValue,
                evt.EventType, evt.GoalId, evt.Operation, evt.Status, evt.Detail, evt.PayloadJson));
        }
        public Task<IReadOnlyList<RunEventRecord>> ReadSinceAsync(long afterSequence = 0,
            string? goalId = null, int maxCount = 500, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RunEventRecord>>([]);
    }
}
