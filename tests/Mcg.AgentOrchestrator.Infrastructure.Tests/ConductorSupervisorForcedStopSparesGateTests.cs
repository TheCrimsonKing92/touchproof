using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each tree owns its processes, events and attempt directory.
[Xunit.Trait("Isolation", "ProcessSpawning")]
public sealed class ConductorSupervisorForcedStopSparesGateTests
{
    [Fact]
    public async Task ForcedStop_SparesLiveHolderAndCustodian_StopsConductorAndNonGateChild()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var (lease, _) = tree.ClaimGate(grouped: false);

        await ForceStopAsync(tree, lease);

        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Conductor));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.NonGate));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.UnassociatedChild));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Holder));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Custodian));
    }

    [Fact]
    public async Task ObserveAfterForcedStop_SameAttemptIsNotJobGoneOrReleased()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var (lease, binding) = tree.ClaimGate(grouped: true);

        await ForceStopAsync(tree, lease);
        var observation = lease.Observe(binding);

        Assert.NotEqual("job-gone-after-custody", observation.Reason);
        Assert.NotEqual("Released", lease.Read(binding).Phase);
        Assert.True(observation.ReservesCapacity, observation.Reason);
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Holder));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Custodian));
    }

    [Fact]
    public async Task OrdinaryCancellation_ObserveChild_SparesLiveHolderAndCustodian()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var (lease, _) = tree.ClaimGate(grouped: false);
        var seam = new SystemConductorSupervisorHandoffSeam(Path.Combine(tree.Root, "continuity"),
            liveGateHolders: () => AcceptanceHolderLease.LiveHolders(tree.Root, lease));
        using var cancellation = new CancellationTokenSource();
        var child = new ConductorSupervisorActiveChild(
            new(tree.Conductor.ProcessId, tree.Conductor.StartedAt),
            Path.Combine(tree.Root, "exit.json"), Path.Combine(tree.Root, "out.log"),
            Path.Combine(tree.Root, "err.log"), 1);
        var observation = seam.ObserveChildAsync(child, cancellation.Token);
        cancellation.Cancel();
        var result = await observation.WaitAsync(TestContext.Current.CancellationToken);

        Assert.False(child.TickStallStop.IsCancellationRequested);
        Assert.True(result.ForcedStop);
        Assert.True(result.TerminationConfirmed);
        AssertGateSpared(tree);
    }

    [Fact]
    public async Task OrdinaryCancellation_ProcessHost_SparesLiveHolderAndCustodian()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        await CancelHostAsync(tree, supplySource: true);
        AssertGateSpared(tree);
    }

    [Fact]
    public async Task ProcessHostCancellation_WithoutLiveGateHolderSource_StopsWholeTree()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        await CancelHostAsync(tree, supplySource: false);
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Conductor));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.NonGate));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.UnassociatedChild));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Holder));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Custodian));
    }

    [Fact]
    public async Task ForcedStop_SparesRegisteredWorkerAndDescendants()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var worker = WorkerEntry(tree.Holder);

        StopWithWorker(tree, worker);

        AssertWorkerSpared(tree);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("image")]
    [InlineData("released")]
    [InlineData("owner")]
    public async Task ForcedStop_RejectsInvalidWorker(string defect)
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var worker = WorkerEntry(tree.Holder);
        worker = defect switch
        {
            "start" => worker with { ProcessStartedAt = worker.ProcessStartedAt.AddTicks(-1) },
            "image" => worker with { ImagePath = Path.Combine(Environment.SystemDirectory, "cmd.exe") },
            "released" => worker with { ReleasedAt = DateTimeOffset.UtcNow },
            "owner" => worker with { OwnerId = $"pid:{worker.ProcessId}" },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };

        StopWithWorker(tree, worker);

        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Conductor));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.NonGate));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Holder));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Custodian));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.UnassociatedChild));
    }

    [Fact]
    public async Task ProcessHostCancellation_SparesRegisteredWorker()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        await CancelHostAsync(tree, supplySource: false, activeWorkers: () => [WorkerEntry(tree.Holder)]);
        AssertWorkerSpared(tree);
    }

    [Fact]
    public async Task ObserveChildCancellation_SparesRegisteredWorker()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var seam = new SystemConductorSupervisorHandoffSeam(Path.Combine(tree.Root, "continuity"),
            activeWorkers: () => [WorkerEntry(tree.Holder)]);
        using var cancellation = new CancellationTokenSource();
        var child = new ConductorSupervisorActiveChild(
            new(tree.Conductor.ProcessId, tree.Conductor.StartedAt),
            Path.Combine(tree.Root, "exit.json"), Path.Combine(tree.Root, "out.log"),
            Path.Combine(tree.Root, "err.log"), 1);
        var observation = seam.ObserveChildAsync(child, cancellation.Token);
        cancellation.Cancel();
        var result = await observation.WaitAsync(TestContext.Current.CancellationToken);

        Assert.True(result.ForcedStop);
        Assert.True(result.TerminationConfirmed);
        AssertWorkerSpared(tree);
    }

    [Fact]
    public async Task StopPending_SparesRegisteredWorkerAndDescendants()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var seam = new SystemConductorSupervisorHandoffSeam(Path.Combine(tree.Root, "continuity"),
            activeWorkers: () => [WorkerEntry(tree.Holder)]);

        seam.StopPending(new(tree.Conductor.ProcessId, tree.Conductor.StartedAt));

        AssertWorkerSpared(tree);
    }

    [Fact]
    public async Task StopPending_SparesLiveHolderAndCustodian()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var (lease, _) = tree.ClaimGate(grouped: false);
        var seam = new SystemConductorSupervisorHandoffSeam(Path.Combine(tree.Root, "continuity"),
            liveGateHolders: () => AcceptanceHolderLease.LiveHolders(tree.Root, lease));

        seam.StopPending(new(tree.Conductor.ProcessId, tree.Conductor.StartedAt));

        AssertGateSpared(tree);
    }

    [Fact]
    public async Task StopPending_WithoutSources_StopsWholeTree()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var seam = new SystemConductorSupervisorHandoffSeam(Path.Combine(tree.Root, "continuity"));

        seam.StopPending(new(tree.Conductor.ProcessId, tree.Conductor.StartedAt));

        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Conductor));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.NonGate));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Holder));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Custodian));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.UnassociatedChild));
    }

    [Fact]
    public async Task StopPending_IdentityMismatch_LeavesProcessRunning()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var seam = new SystemConductorSupervisorHandoffSeam(Path.Combine(tree.Root, "continuity"),
            activeWorkers: () => []);

        seam.StopPending(new(tree.Conductor.ProcessId, tree.Conductor.StartedAt.AddTicks(-1)));

        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Conductor));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.NonGate));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Holder));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Custodian));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.UnassociatedChild));
    }

    [Fact]
    public async Task LoopStopFailedSuccessor_SparesRegisteredWorkerAndDescendants()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();

        ConductorLoopHandoff.StopFailedSuccessor(
            new ConductorSupervisorProcessIdentity(tree.Conductor.ProcessId, tree.Conductor.StartedAt),
            liveGateHolders: null, activeWorkers: () => [WorkerEntry(tree.Holder)]);

        AssertWorkerSpared(tree);
    }

    [Fact]
    public async Task LoopStopFailedSuccessor_SparesLiveHolderAndCustodian()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();
        var (lease, _) = tree.ClaimGate(grouped: false);

        ConductorLoopHandoff.StopFailedSuccessor(
            new ConductorSupervisorProcessIdentity(tree.Conductor.ProcessId, tree.Conductor.StartedAt),
            liveGateHolders: () => AcceptanceHolderLease.LiveHolders(tree.Root, lease), activeWorkers: null);

        AssertGateSpared(tree);
    }

    [Fact]
    public async Task LoopStopFailedSuccessor_WithoutSources_StopsWholeTree()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();

        ConductorLoopHandoff.StopFailedSuccessor(
            new ConductorSupervisorProcessIdentity(tree.Conductor.ProcessId, tree.Conductor.StartedAt));

        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Conductor));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.NonGate));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Holder));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Custodian));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.UnassociatedChild));
    }

    [Fact]
    public async Task LoopStopFailedSuccessor_IdentityMismatch_LeavesProcessRunning()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();

        ConductorLoopHandoff.StopFailedSuccessor(
            new ConductorSupervisorProcessIdentity(tree.Conductor.ProcessId, tree.Conductor.StartedAt.AddTicks(-1)),
            liveGateHolders: null, activeWorkers: () => []);

        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Conductor));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.NonGate));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Holder));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Custodian));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.UnassociatedChild));
    }

    [Fact]
    public async Task CreateHandoffOptions_FailedSuccessorStop_SparesActiveWorkspaceWorker()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        tree.Start();

        var root = SharedTestSupport.CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
            var context = new CliExecutionContext(new AgentOrchestratorKernel(), workspace,
                new InMemoryModelProviderRegistry([]), AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), null);
            var options = CliConductLoopStartup.CreateHandoffOptions(context, [], Path.Combine(root, "stop"));
            new SpawnRegistry(workspace.SqliteStatePath).Register($"{Guid.NewGuid():N}:{Guid.NewGuid():N}", tree.Holder);

            options.StopFailedSuccessor!(new ConductorSupervisorProcessIdentity(tree.Conductor.ProcessId, tree.Conductor.StartedAt));

            AssertWorkerSpared(tree);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    private static SpawnRegistryEntry WorkerEntry(SpawnProcessIdentity identity) =>
        new(1, $"{Guid.NewGuid():N}:{Guid.NewGuid():N}", identity.ProcessId, identity.StartedAt,
            identity.ImagePath, DateTimeOffset.UtcNow, null, null, null, null, null, SpawnRegistryLifecycle.Owned);

    private static void StopWithWorker(StandInTree tree, SpawnRegistryEntry worker)
    {
        var conductor = tree.ConductorProcess;
        Assert.True(ConductorForcedStop.Stop(conductor.Id, tree.Conductor.StartedAt,
            () => TestOwnedProcessStop.StopRootIfSame(conductor, tree.Conductor, TimeSpan.FromSeconds(5)),
            () => conductor.HasExited, () => [], () => [worker]));
    }

    private static void AssertWorkerSpared(StandInTree tree)
    {
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Conductor));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.NonGate));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Holder));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Custodian));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.UnassociatedChild));
    }

    private static void AssertGateSpared(StandInTree tree)
    {
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.Conductor));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.NonGate));
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(tree.UnassociatedChild));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Holder));
        Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Custodian));
    }

    private static async Task CancelHostAsync(StandInTree tree, bool supplySource,
        Func<IReadOnlyList<SpawnRegistryEntry>>? activeWorkers = null)
    {
        AcceptanceHolderLease? lease = null;
        var host = new SystemConductorSupervisorProcessHost(_ => tree.ConductorStartInfo(),
            liveGateHolders: supplySource ? () => AcceptanceHolderLease.LiveHolders(tree.Root, lease!) : null,
            activeWorkers: activeWorkers);
        using var cancellation = new CancellationTokenSource();
        var conductorPid = 0;
        var request = new ConductorSupervisorProcessRequest([], Environment.SystemDirectory,
            Path.Combine(tree.Root, "exit.json"), Path.Combine(tree.Root, "out.log"),
            Path.Combine(tree.Root, "err.log"), OnProcessStarted: pid => conductorPid = pid);
        var run = host.RunAsync(request, cancellation.Token);
        ConductorSupervisorProcessResult result;
        try
        {
            // RunAsync reports the pid before its first await.
            if (run.IsCompleted) await run;
            tree.AwaitReady(conductorPid);
            if (activeWorkers is null)
                (lease, _) = tree.ClaimGate(grouped: false);
        }
        finally
        {
            cancellation.Cancel();
            result = await run.WaitAsync(TestContext.Current.CancellationToken);
        }
        Assert.False(request.TickStallStop.IsCancellationRequested);
        Assert.True(result.ForcedStop);
        Assert.True(result.TerminationConfirmed);
    }

    private static async Task ForceStopAsync(StandInTree tree, AcceptanceHolderLease lease)
    {
        var seam = new SystemConductorSupervisorHandoffSeam(Path.Combine(tree.Root, "continuity"),
            liveGateHolders: () => AcceptanceHolderLease.LiveHolders(tree.Root, lease));
        using var stall = new CancellationTokenSource();
        var child = new ConductorSupervisorActiveChild(
            new(tree.Conductor.ProcessId, tree.Conductor.StartedAt),
            Path.Combine(tree.Root, "exit.json"), Path.Combine(tree.Root, "out.log"),
            Path.Combine(tree.Root, "err.log"), 1) { TickStallStop = stall.Token };
        var observation = seam.ObserveChildAsync(child, stall.Token);
        stall.Cancel();
        var result = await observation.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(result.ForcedStop);
        Assert.True(result.TerminationConfirmed);
    }

    private static SpawnTrackedProcessStatus Classify(SpawnProcessIdentity identity) =>
        AcceptanceHolderIdentity.Classify(identity.ProcessId, identity.StartedAt, identity.ImagePath);

    private sealed class StandInTree : IAsyncDisposable
    {
        private const string Script = """
            param([string]$Role, [string]$FixtureRoot, [string]$EventPrefix)
            $ErrorActionPreference = 'Stop'
            function Start-StandIn([string]$ChildRole) {
                $arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$PSCommandPath`" " +
                    "-Role $ChildRole -FixtureRoot `"$FixtureRoot`" -EventPrefix $EventPrefix"
                $start = New-Object System.Diagnostics.ProcessStartInfo
                $start.FileName = Join-Path $PSHOME 'powershell.exe'
                $start.WorkingDirectory = $PSHOME
                $start.Arguments = $arguments
                $start.UseShellExecute = $false
                $start.CreateNoWindow = $true
                $start.RedirectStandardInput = $true
                $start.RedirectStandardOutput = $true
                $start.RedirectStandardError = $true
                $child = [Diagnostics.Process]::Start($start)
                $child.Dispose()
            }
            $stop = [Threading.EventWaitHandle]::OpenExisting("$EventPrefix-stop")
            $ready = [Threading.EventWaitHandle]::OpenExisting("$EventPrefix-$Role")
            if ($Role -eq 'conductor') {
                Start-StandIn 'holder'
                Start-StandIn 'non-gate'
            }
            if ($Role -eq 'holder') {
                Start-StandIn 'custodian'
                Start-StandIn 'unassociated'
            }
            [IO.File]::WriteAllText((Join-Path $FixtureRoot "$Role.pid"), "$PID")
            [void]$ready.Set()
            [void]$stop.WaitOne()
            """;

        private readonly string _eventPrefix = $"Local\\forced-stop-{Guid.NewGuid():N}";
        private readonly Dictionary<string, EventWaitHandle> _ready = [];
        private readonly EventWaitHandle _stop;
        private readonly Dictionary<string, (SpawnProcessIdentity Identity, Process Process)> _standIns = [];
        private HandleListLaunchedProcess? _conductor;

        internal StandInTree()
        {
            Directory.CreateDirectory(Root);
            _stop = CreateEvent("stop");
            foreach (var role in new[] { "conductor", "holder", "custodian", "non-gate", "unassociated" })
                _ready.Add(role, CreateEvent(role));
        }

        internal string Root { get; } = Path.Combine(Path.GetTempPath(), $"forced-stop-{Guid.NewGuid():N}");
        internal SpawnProcessIdentity Conductor => _standIns["conductor"].Identity;
        internal Process ConductorProcess => _standIns["conductor"].Process;
        internal SpawnProcessIdentity Holder => _standIns["holder"].Identity;
        internal SpawnProcessIdentity Custodian => _standIns["custodian"].Identity;
        internal SpawnProcessIdentity NonGate => _standIns["non-gate"].Identity;
        internal SpawnProcessIdentity UnassociatedChild => _standIns["unassociated"].Identity;

        internal void Start()
        {
            _conductor = HandleListProcessLauncher.StartSuppressed(ConductorStartInfo())
                ?? throw new InvalidOperationException("Conductor stand-in did not start.");
            AwaitReady(_conductor.Id);
        }

        internal ProcessStartInfo ConductorStartInfo()
        {
            var scriptPath = Path.Combine(Root, "tree.ps1");
            File.WriteAllText(scriptPath, Script);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
                "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                CreateNoWindow = true,
                WorkingDirectory = Environment.SystemDirectory,
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-File", scriptPath, "-Role", "conductor", "-FixtureRoot", Root, "-EventPrefix", _eventPrefix })
            {
                start.ArgumentList.Add(argument);
            }
            return start;
        }

        internal void AwaitReady(int conductorPid)
        {
            foreach (var (role, ready) in _ready)
            {
                Assert.True(ready.WaitOne(TimeSpan.FromSeconds(30)),
                    $"The {role} stand-in did not signal readiness.");
                var pid = int.Parse(File.ReadAllText(Path.Combine(Root, role + ".pid")),
                    System.Globalization.CultureInfo.InvariantCulture);
                var process = Process.GetProcessById(pid);
                try
                {
                    // Keep the handle from readiness through teardown so PID reuse cannot change what we wait for.
                    _ = process.SafeHandle;
                    var identity = SpawnedProcessIdentity.Read(process);
                    _standIns.Add(role, (identity, process));
                }
                catch
                {
                    process.Dispose();
                    throw;
                }
                Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(_standIns[role].Identity));
            }
            Assert.Equal(conductorPid, Conductor.ProcessId);
            var descendants = WindowsNativeProcessInspection.ReadIdentityBoundDescendants(Conductor.ProcessId);
            Assert.Null(descendants.Failure);
            Assert.Equal(Conductor.ProcessId, descendants.Records[Holder.ProcessId].ParentProcessId);
            Assert.Equal(Conductor.ProcessId, descendants.Records[NonGate.ProcessId].ParentProcessId);
            Assert.Equal(Holder.ProcessId, descendants.Records[Custodian.ProcessId].ParentProcessId);
            Assert.Equal(Holder.ProcessId, descendants.Records[UnassociatedChild.ProcessId].ParentProcessId);
        }

        internal (AcceptanceHolderLease Lease, AcceptanceHolderBinding Binding) ClaimGate(bool grouped)
        {
            const string attemptId = "gate-attempt";
            var directory = grouped ? Path.Combine(Root, "grouped-gate-attempts")
                : Path.Combine(Root, "acceptance-gate-attempts", "gate-goal");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, attemptId + AttemptRecordGroup.MetadataSuffix);
            AcceptanceHolderBinding binding;
            if (grouped)
            {
                var attempt = new ConductorGroupedGateAttempt(attemptId, "gate", [], "main", "combined",
                    "manifest", "candidate", Holder.StartedAt, Holder.ProcessId, Conductor.ProcessId,
                    path, "", "", "", "", Root, "{}") { HolderContractVersion = 1 };
                File.WriteAllText(path, JsonSerializer.Serialize(attempt));
                binding = AcceptanceHolderBinding.For(attempt);
            }
            else
            {
                var attempt = new ConductorParallelAcceptanceAttempt(attemptId, "gate-goal", "gate", 0,
                    "branch", "main", Holder.StartedAt, Holder.StartedAt, Holder.ProcessId,
                    ConductorParallelAcceptanceAttemptOutcome.Running, "", "", "", "", "", path)
                    { HolderContractVersion = 1, HolderCandidateKey = "gate-goal:branch:main" };
                File.WriteAllText(path, JsonSerializer.Serialize(attempt, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                binding = AcceptanceHolderBinding.For(attempt);
            }

            var lease = new AcceptanceHolderLease(
                attach: _ => new StandInCustody(Custodian),
                job: (_, _, status, _) => Classify(Custodian) == SpawnTrackedProcessStatus.LiveMatch
                    ? new(status == SpawnTrackedProcessStatus.LiveMatch, false, "job-active:1")
                    : new(false, false, "job-open-error:2"));
            lease.Reserve(binding, Conductor);
            using (lease.Claim(binding, Holder)) { }
            Assert.Equal(Holder, lease.Read(binding).Holder);
            Assert.Equal(Custodian, lease.Read(binding).Custodian);
            return (lease, binding);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _stop.Set();
                using var deadline = new CancellationTokenSource(TestHangGuard.Bound);
                var conductorExit = _conductor?.WaitForExitAsync(deadline.Token) ?? Task.CompletedTask;
                await Task.WhenAll(_standIns.Values.Select(standIn => standIn.Process.WaitForExitAsync(deadline.Token))
                    .Append(conductorExit));
            }
            finally
            {
                foreach (var standIn in _standIns.Values) standIn.Process.Dispose();
                _conductor?.Dispose();
                foreach (var ready in _ready.Values) ready.Dispose();
                _stop.Dispose();
            }
            Directory.Delete(Root, recursive: true);
        }

        private EventWaitHandle CreateEvent(string role) =>
            new(false, EventResetMode.ManualReset, $"{_eventPrefix}-{role}");

        private sealed class StandInCustody(SpawnProcessIdentity custodian) : IAcceptanceJobCustody
        {
            public SpawnProcessIdentity CustodianIdentity => custodian;
            public void Dispose() { }
        }
    }
}
