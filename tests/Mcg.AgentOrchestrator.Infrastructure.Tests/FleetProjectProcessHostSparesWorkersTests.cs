using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each tree owns its processes, events and attempt directory.
[Xunit.Trait("Isolation", "ProcessSpawning")]
public sealed class FleetProjectProcessHostSparesWorkersTests
{
    [Fact]
    public Task Cancel_RegisteredProjectWorker_SparesWorkerAndKillsConductorTree() =>
        CancelAsync(worker: true);

    [Fact]
    public Task Cancel_RegisteredProjectGateHolder_SparesHolderAndCustodian() =>
        CancelAsync(worker: false);

    [Fact]
    public Task Cancel_UnmatchedWorkingDirectory_EndsWholeTree() =>
        CancelAsync(worker: true, unmatched: true);

    [Fact]
    public Task Cancel_TwoProjects_SparesOnlyMatchedProjectWorker() =>
        CancelAsync(worker: true, twoProjects: true);

    [Fact]
    public Task Cancel_TwoProjects_SparesOnlyMatchedProjectGateHolder() =>
        CancelAsync(worker: false, twoProjects: true);

    [Fact]
    public Task Cancel_SharedRoot_SparesOnlyNamedProjectWorker() =>
        CancelAsync(worker: true, twoProjects: true, sharedRoot: true);

    private static async Task CancelAsync(bool worker, bool unmatched = false, bool twoProjects = false,
        bool sharedRoot = false)
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tree = new StandInTree();
        OrchestratorProject Project(string name) =>
            new(name, Directory.CreateDirectory(Path.Combine(tree.Root, name)).FullName)
            {
                DataRootDirectory = Path.Combine(tree.Root, name + "-data")
            };

        var project = Project("target");
        var workspace = project.ResolveWorkspace();
        var projects = new List<OrchestratorProject> { project };
        if (twoProjects)
        {
            var other = Project("other");
            projects.Insert(0, sharedRoot ? other with { RootDirectory = project.RootDirectory } : other);
        }
        var workingDirectory = unmatched
            ? Directory.CreateDirectory(Path.Combine(project.RootDirectory, "nested")).FullName
            : project.RootDirectory;
        var gateReads = new List<string>();
        var workerReads = new List<string>();
        var host = new FleetProjectProcessHost(() => projects, _ => tree.ConductorStartInfo(),
            readGateHolders: twoProjects ? directory =>
            {
                gateReads.Add(directory);
                return AcceptanceHolderLease.LiveHolders(directory);
            } : null,
            readActiveWorkers: twoProjects ? path =>
            {
                workerReads.Add(path);
                return new SpawnRegistry(path).ListActive();
            } : null);

        using var cancellation = new CancellationTokenSource();
        var conductorPid = 0;
        var request = new ConductorSupervisorProcessRequest(["conduct", "--loop", "--watch", "--project=" + project.Name], workingDirectory,
            Path.Combine(tree.Root, "exit.json"), Path.Combine(tree.Root, "out.log"),
            Path.Combine(tree.Root, "err.log"), OnProcessStarted: pid => conductorPid = pid);
        var run = host.RunAsync(request, cancellation.Token);
        ConductorSupervisorProcessResult result;
        try
        {
            if (run.IsCompleted) await run;
            tree.AwaitReady(conductorPid);
            if (worker)
                Register(workspace.SqliteStatePath, tree.Holder);
            else
                tree.ClaimGate(workspace.OrchestratorDirectory);

            // This registration would incorrectly spare a descendant if the fleet pooled sources.
            if (twoProjects)
            {
                Register(projects[0].ResolveWorkspace().SqliteStatePath,
                    worker ? tree.NonGate : tree.UnassociatedChild);
                Assert.Empty(workerReads);
                Assert.Empty(gateReads);
            }
        }
        finally
        {
            cancellation.Cancel();
            result = await run.WaitAsync(TestHangGuard.Bound, TestContext.Current.CancellationToken);
        }

        Assert.True(result.ForcedStop);
        Assert.True(result.TerminationConfirmed);
        if (twoProjects)
        {
            Assert.Equal(new[] { workspace.SqliteStatePath }, workerReads);
            Assert.Equal(new[] { workspace.OrchestratorDirectory }, gateReads);
        }

        AssertStopped(tree.Conductor);
        AssertStopped(tree.NonGate);
        if (unmatched)
        {
            AssertStopped(tree.Holder);
            AssertStopped(tree.Custodian);
        }
        else
        {
            Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Holder));
            Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.Custodian));
        }
        if (worker && !unmatched)
            Assert.Equal(SpawnTrackedProcessStatus.LiveMatch, Classify(tree.UnassociatedChild));
        else
            AssertStopped(tree.UnassociatedChild);
    }

    private static void Register(string path, SpawnProcessIdentity identity)
    {
        StateDbMigrations.EnsureUpToDate(path);
        var registry = new SpawnRegistry(path);
        registry.Register($"{Guid.NewGuid():N}:{Guid.NewGuid():N}", identity);
        Assert.Contains(registry.ListActive(), entry => entry.ProcessId == identity.ProcessId);
    }

    private static void AssertStopped(SpawnProcessIdentity identity) =>
        Assert.Equal(SpawnTrackedProcessStatus.DeadOrRecycled, Classify(identity));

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

        internal StandInTree()
        {
            Directory.CreateDirectory(Root);
            _stop = CreateEvent("stop");
            foreach (var role in new[] { "conductor", "holder", "custodian", "non-gate", "unassociated" })
                _ready.Add(role, CreateEvent(role));
        }

        internal string Root { get; } = Path.Combine(Path.GetTempPath(), $"forced-stop-{Guid.NewGuid():N}");
        internal SpawnProcessIdentity Conductor => _standIns["conductor"].Identity;
        internal SpawnProcessIdentity Holder => _standIns["holder"].Identity;
        internal SpawnProcessIdentity Custodian => _standIns["custodian"].Identity;
        internal SpawnProcessIdentity NonGate => _standIns["non-gate"].Identity;
        internal SpawnProcessIdentity UnassociatedChild => _standIns["unassociated"].Identity;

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

        internal void ClaimGate(string orchestratorDirectory)
        {
            const string attemptId = "gate-attempt";
            var directory = Path.Combine(orchestratorDirectory, "acceptance-gate-attempts", "gate-goal");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, attemptId + AttemptRecordGroup.MetadataSuffix);
            var attempt = new ConductorParallelAcceptanceAttempt(attemptId, "gate-goal", "gate", 0,
                "branch", "main", Holder.StartedAt, Holder.StartedAt, Holder.ProcessId,
                ConductorParallelAcceptanceAttemptOutcome.Running, "", "", "", "", "", path)
                { HolderContractVersion = 1, HolderCandidateKey = "gate-goal:branch:main" };
            File.WriteAllText(path, JsonSerializer.Serialize(attempt, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var binding = AcceptanceHolderBinding.For(attempt);

            var lease = new AcceptanceHolderLease(
                attach: _ => new StandInCustody(Custodian),
                job: (_, _, status, _) => Classify(Custodian) == SpawnTrackedProcessStatus.LiveMatch
                    ? new(status == SpawnTrackedProcessStatus.LiveMatch, false, "job-active:1")
                    : new(false, false, "job-open-error:2"));
            lease.Reserve(binding, Conductor);
            using (lease.Claim(binding, Holder)) { }
            Assert.Equal(Holder, lease.Read(binding).Holder);
            Assert.Equal(Custodian, lease.Read(binding).Custodian);
            Assert.Single(AcceptanceHolderLease.LiveHolders(orchestratorDirectory));
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _stop.Set();
                using var deadline = new CancellationTokenSource(TestHangGuard.Bound);
                await Task.WhenAll(_standIns.Values.Select(standIn => standIn.Process.WaitForExitAsync(deadline.Token)));
            }
            finally
            {
                foreach (var standIn in _standIns.Values) standIn.Process.Dispose();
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
