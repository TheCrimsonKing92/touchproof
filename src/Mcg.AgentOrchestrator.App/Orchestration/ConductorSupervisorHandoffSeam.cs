using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record ConductorSupervisorBuildIdentity(string CommitSha, string RunDirectory);

internal sealed record ConductorSupervisorProcessIdentity(int ProcessId, DateTimeOffset StartedAt);

internal sealed record ConductorSupervisorBuildSnapshot(
    string CommitSha, string RunDirectory, string AppDllPath);

internal sealed record ConductorSupervisorPendingSnapshot(
    string RunDirectory, string AppDllPath, string RepositoryHead,
    string StagedSourceCommit, string SelfCheckDetail);

internal sealed record ConductorSupervisorHandoffRecord(
    string Token,
    ConductorSupervisorProcessIdentity Incumbent,
    ConductorSupervisorBuildIdentity FromBuild,
    ConductorSupervisorBuildSnapshot AdoptedBuild,
    ConductorSupervisorPendingSnapshot? PendingSuccessor,
    int RenewalsWithoutProgress,
    string? BlockedActivationCommit,
    int ConsecutiveFailures,
    string ReadyPath,
    ConductorSupervisorActiveChild? ActiveChild = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResolverObservationHandoff = null);

internal sealed record ConductorSupervisorReadyRecord(
    string Token, ConductorSupervisorProcessIdentity Successor,
    ConductorSupervisorBuildIdentity Build);

internal sealed record ConductorSupervisorActiveChild(
    ConductorSupervisorProcessIdentity Process, string ExitArtifactPath,
    string StdoutPath, string StderrPath, int Attempt)
{
    [JsonIgnore]
    internal CancellationToken TickStallStop { get; init; }
}

internal interface IConductorSupervisorHandoffSeam
{
    string? IncomingRecordPath { get; }
    ConductorSupervisorProcessIdentity Self { get; }
    void Acquire(ConductorSupervisorBuildIdentity build);
    bool IsOwner(ConductorSupervisorProcessIdentity process);
    void Transfer(ConductorSupervisorProcessIdentity from, ConductorSupervisorProcessIdentity to,
        ConductorSupervisorBuildIdentity build);
    string WriteRecord(ConductorSupervisorHandoffRecord record);
    ConductorSupervisorHandoffRecord ReadRecord(string path);
    void WriteReady(string path, ConductorSupervisorReadyRecord ready);
    ConductorSupervisorReadyRecord? ReadReady(string path);
    ConductLoopLaunchResult Launch(ConductLoopLaunchRequest request);
    bool IsAlive(ConductorSupervisorProcessIdentity process);
    bool IsRunning(int processId);
    ConductorSupervisorProcessIdentity Identify(int processId);
    Task<ConductorSupervisorProcessResult> ObserveChildAsync(
        ConductorSupervisorActiveChild child, CancellationToken cancellationToken);
    void StopPending(ConductorSupervisorProcessIdentity identity);
}

internal sealed record ConductorSupervisorHandoffOptions(
    IConductorSupervisorHandoffSeam Seam,
    ConductorSupervisorBuildIdentity OwnBuild,
    TimeSpan Timeout,
    TimeSpan PollDelay);

internal sealed class SystemConductorSupervisorHandoffSeam : IConductorSupervisorHandoffSeam
{
    internal const string InboundEnvironmentVariable = "MCG_ORCHESTRATOR_SUPERVISOR_HANDOFF_RECORD";
    private readonly string _directory;
    private readonly string _leasePath;
    private readonly Dictionary<int, DateTimeOffset> _launched = [];
    private readonly Action<int>? _leaseRetryDelay;
    private readonly Func<IReadOnlyList<AcceptanceHolderLeaseRecord>>? _liveGateHolders;
    private readonly Func<IReadOnlyList<SpawnRegistryEntry>>? _activeWorkers;
    internal const int LeaseOpenAttempts = 40;

    internal SystemConductorSupervisorHandoffSeam(string directory, Action<int>? leaseRetryDelay = null,
        Func<IReadOnlyList<AcceptanceHolderLeaseRecord>>? liveGateHolders = null,
        Func<IReadOnlyList<SpawnRegistryEntry>>? activeWorkers = null)
    {
        _leaseRetryDelay = leaseRetryDelay;
        _liveGateHolders = liveGateHolders;
        _activeWorkers = activeWorkers;
        _directory = directory;
        _leasePath = Path.Combine(directory, "conduct-supervisor.lock");
        IncomingRecordPath = Environment.GetEnvironmentVariable(InboundEnvironmentVariable);
        Environment.SetEnvironmentVariable(InboundEnvironmentVariable, null);
        using var process = Process.GetCurrentProcess();
        Self = new ConductorSupervisorProcessIdentity(process.Id,
            new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero));
    }

    public string? IncomingRecordPath { get; }
    public ConductorSupervisorProcessIdentity Self { get; }

    internal static ConductorSupervisorBuildIdentity ReadOwnBuild()
    {
        var runDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var marker = Path.Combine(runDirectory, "Mcg.AgentOrchestrator.App.dll.git-head");
        var commit = File.Exists(marker) ? File.ReadAllText(marker).Trim() : "unknown";
        return new ConductorSupervisorBuildIdentity(string.IsNullOrWhiteSpace(commit) ? "unknown" : commit,
            runDirectory);
    }

    public void Acquire(ConductorSupervisorBuildIdentity build)
    {
        Directory.CreateDirectory(_directory);
        using var stream = OpenLease();
        var owner = ReadLease(stream);
        if (owner is not null && !owner.Process.Equals(Self) && IsAlive(owner.Process))
            throw new InvalidOperationException($"Supervisor lease held by live pid {owner.Process.ProcessId}.");
        WriteLease(stream, new LeaseOwner(Self, build));
    }

    public bool IsOwner(ConductorSupervisorProcessIdentity process)
    {
        try
        {
            using var stream = OpenLease();
            return ReadLease(stream)?.Process.Equals(process) == true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public void Transfer(ConductorSupervisorProcessIdentity from, ConductorSupervisorProcessIdentity to,
        ConductorSupervisorBuildIdentity build)
    {
        using var stream = OpenLease();
        if (ReadLease(stream)?.Process.Equals(from) != true)
            throw new InvalidOperationException("Supervisor lease changed before handoff.");
        WriteLease(stream, new LeaseOwner(to, build));
    }

    public string WriteRecord(ConductorSupervisorHandoffRecord record)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, $"supervisor-handoff-{record.Token}.json");
        WriteAtomic(path, record);
        return path;
    }

    public ConductorSupervisorHandoffRecord ReadRecord(string path)
    {
        // Claim the exact artifact atomically before publishing readiness. A second
        // consumer must fail even while the incumbent still owns the lease.
        var claimedPath = path + ".claimed";
        File.Move(path, claimedPath, overwrite: false);
        return JsonSerializer.Deserialize<ConductorSupervisorHandoffRecord>(File.ReadAllText(claimedPath))
            ?? throw new InvalidDataException("Supervisor handoff record is empty.");
    }

    public void WriteReady(string path, ConductorSupervisorReadyRecord ready) => WriteAtomic(path, ready);

    public ConductorSupervisorReadyRecord? ReadReady(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<ConductorSupervisorReadyRecord>(File.ReadAllText(path)); }
        catch (IOException) { return null; }
        catch (JsonException) { return null; }
    }

    public ConductLoopLaunchResult Launch(ConductLoopLaunchRequest request)
    {
        var launched = ConductorLoopHandoff.LaunchDetached(request);
        if (launched.StartedAt is not { } startedAt)
            throw new InvalidOperationException("Launched successor start time was unavailable.");
        _launched[launched.ProcessId] = startedAt;
        return launched;
    }

    public bool IsAlive(ConductorSupervisorProcessIdentity process)
    {
        switch (ProcessLivenessProbe.Probe(process.ProcessId, process.StartedAt))
        {
            case ProcessLiveness.Live:
                return true;
            case ProcessLiveness.Exited:
                return false;
            case ProcessLiveness.Unknown:
                Trace.TraceWarning($"{nameof(SystemConductorSupervisorHandoffSeam)}: liveness unknown for pid {process.ProcessId}. Preserving supervisor ownership.");
                return true;
            default:
                throw new InvalidOperationException("Unexpected process liveness result.");
        }
    }

    public bool IsRunning(int processId) =>
        _launched.TryGetValue(processId, out var startedAt) &&
        IsAlive(new ConductorSupervisorProcessIdentity(processId, startedAt));

    public ConductorSupervisorProcessIdentity Identify(int processId)
    {
        using var process = Process.GetProcessById(processId);
        return new ConductorSupervisorProcessIdentity(processId,
            new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero));
    }

    public async Task<ConductorSupervisorProcessResult> ObserveChildAsync(
        ConductorSupervisorActiveChild child, CancellationToken cancellationToken)
    {
        Process process;
        try { process = Process.GetProcessById(child.Process.ProcessId); }
        catch (ArgumentException)
        {
            return MissingExitCode();
        }
        using (process)
        {
            try
            {
                // Keep the process handle through the identity check and exit observation.
                _ = process.SafeHandle;
                if (new DateTimeOffset(process.StartTime.ToUniversalTime()) != child.Process.StartedAt)
                    return MissingExitCode();
            }
            catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode is 87 or 1168)
            {
                return MissingExitCode();
            }

            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var forcedStop = !process.HasExited;
                if (forcedStop && OperatingSystem.IsWindows() &&
                    (_liveGateHolders is not null || _activeWorkers is not null))
                {
                    return MissingExitCode(ConductorForcedStop.Stop(process.Id, child.Process.StartedAt,
                        () => process.Kill(), () => process.WaitForExit(5000), _liveGateHolders, _activeWorkers), forcedStop);
                }
                if (forcedStop)
                    process.Kill(entireProcessTree: true);
                return MissingExitCode(!forcedStop || process.WaitForExit(5000), forcedStop);
            }
            try
            {
                return new ConductorSupervisorProcessResult(process.ExitCode, child.Process.ProcessId,
                    child.StdoutPath, child.StderrPath, ProcessStartedAt: child.Process.StartedAt);
            }
            catch (InvalidOperationException)
            {
                return MissingExitCode();
            }
        }

        ConductorSupervisorProcessResult MissingExitCode(bool terminated = true, bool forcedStop = false) =>
            new(-1, child.Process.ProcessId, child.StdoutPath, child.StderrPath, terminated,
                ForcedStop: forcedStop, ExitCodeObserved: false);
    }

    public void StopPending(ConductorSupervisorProcessIdentity identity)
    {
        if (!OperatingSystem.IsWindows() || (_liveGateHolders is null && _activeWorkers is null))
        {
            ConductorLoopHandoff.StopFailedSuccessor(identity);
            return;
        }
        if (identity.ProcessId == Environment.ProcessId)
            throw new InvalidOperationException("Refusing to stop the incumbent conductor process.");

        Process process;
        try { process = Process.GetProcessById(identity.ProcessId); }
        catch (ArgumentException)
        {
            Refuse("exited");
            return;
        }
        using (process)
        {
            try
            {
                _ = process.SafeHandle;
                if (process.HasExited)
                {
                    Refuse("exited");
                    return;
                }
                if (new DateTimeOffset(process.StartTime.ToUniversalTime()) != identity.StartedAt)
                {
                    Refuse("identity-mismatch");
                    return;
                }
            }
            catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode is 87 or 1168)
            {
                Refuse("exited");
                return;
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                Refuse("exited");
                return;
            }

            if (!ConductorForcedStop.Stop(process.Id, identity.StartedAt,
                () => process.Kill(), () => process.WaitForExit(5000), _liveGateHolders, _activeWorkers))
                throw new InvalidOperationException(
                    $"Conduct loop successor pid {identity.ProcessId} did not terminate within 5 seconds.");
        }

        void Refuse(string reason)
        {
            Console.WriteLine($"SUCCESSOR_STOP_REFUSED pid={identity.ProcessId} reason={reason}");
            Console.Out.Flush();
        }
    }

    private FileStream OpenLease()
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return new FileStream(_leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when (attempt < LeaseOpenAttempts && IsLeaseContention(ex))
            {
                DelayLeaseRetry(attempt, _leaseRetryDelay);
            }
        }
    }

    internal static bool IsLeaseContention(IOException error) => (error.HResult & 0xFFFF) is 32 or 33;

    internal static void DelayLeaseRetry(int attempt, Action<int>? delay)
    {
        if (delay is not null) delay(attempt);
        else Thread.Sleep(25);
    }

    private static LeaseOwner? ReadLease(FileStream stream)
    {
        if (stream.Length == 0) return null;
        stream.Position = 0;
        return JsonSerializer.Deserialize<LeaseOwner>(stream);
    }

    private static void WriteLease(FileStream stream, LeaseOwner owner)
    {
        stream.SetLength(0);
        stream.Position = 0;
        JsonSerializer.Serialize(stream, owner);
        stream.Flush(flushToDisk: true);
    }

    private static void WriteAtomic<T>(string path, T value)
    {
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(value));
    }

    private sealed record LeaseOwner(ConductorSupervisorProcessIdentity Process,
        ConductorSupervisorBuildIdentity Build);
}

internal static class ConductorForcedStop
{
    internal static bool Stop(int conductorPid, DateTimeOffset conductorStartedAt, Action killConductor,
        Func<bool> confirmExit, Func<IReadOnlyList<AcceptanceHolderLeaseRecord>>? liveGateHolders,
        Func<IReadOnlyList<SpawnRegistryEntry>>? activeWorkers = null)
    {
        var initial = WindowsNativeProcessInspection.ReadIdentityBoundDescendants(conductorPid);
        killConductor();
        var terminated = confirmExit();

        var holders = liveGateHolders?.Invoke() ?? [];
        IReadOnlyList<SpawnRegistryEntry> workers;
        try
        {
            workers = activeWorkers?.Invoke() ?? [];
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[conduct supervisor] Worker snapshot failed: {ex.Message}");
            workers = [];
        }
        var parents = new Dictionary<int, DateTimeOffset> { [conductorPid] = conductorStartedAt };
        var known = new Dictionary<int, ProcessInspectionRecord>(initial.Records);
        var attempted = new HashSet<(int, DateTimeOffset)>();
        while (true)
        {
            // Keep exited intermediates as anchors. A child born just before its parent's
            // termination can first appear on the next enumeration.
            foreach (var item in known.Values)
                if (item.StartedAt is { } startedAt)
                    parents.TryAdd(item.ProcessId, startedAt);

            var sweep = WindowsNativeProcessInspection.ReadDescendantsOfRetainedParents(parents);
            foreach (var item in sweep.Records.Values)
                known[item.ProcessId] = item;

            var protectedIds = ProtectedGateProcesses(known, holders);
            protectedIds.UnionWith(ProtectedWorkerProcesses(known, workers));
            var attemptedAny = false;
            foreach (var item in known.Values)
            {
                if (item.StartedAt is { } startedAt && !protectedIds.Contains(item.ProcessId) &&
                    attempted.Add((item.ProcessId, startedAt)))
                {
                    attemptedAny = true;
                    WindowsNativeProcessInspection.TryTerminateIfMatches(item);
                }
            }
            if (!attemptedAny) return terminated;
        }
    }

    private static HashSet<int> ProtectedWorkerProcesses(Dictionary<int, ProcessInspectionRecord> descendants,
        IReadOnlyList<SpawnRegistryEntry> workers)
    {
        var protectedIds = new HashSet<int>();
        var pending = new Queue<ProcessInspectionRecord>();
        foreach (var worker in workers)
        {
            if (worker.ReleasedAt is not null || !IsWorkerOwner(worker.OwnerId) ||
                worker.ProcessStartedAt == default || string.IsNullOrWhiteSpace(worker.ImagePath) ||
                AcceptanceHolderIdentity.Classify(worker.ProcessId, worker.ProcessStartedAt, worker.ImagePath) !=
                    SpawnTrackedProcessStatus.LiveMatch)
                continue;

            // Only conductor descendants are kill candidates. Bind the observed root to the
            // verified registration before following any parent links.
            var identity = new SpawnProcessIdentity(worker.ProcessId, worker.ProcessStartedAt, worker.ImagePath);
            if (descendants.TryGetValue(worker.ProcessId, out var root) && Matches(root, identity) &&
                protectedIds.Add(root.ProcessId))
                pending.Enqueue(root);
        }

        if (pending.Count == 0) return protectedIds;
        var children = descendants.Values.ToLookup(process => process.ParentProcessId);
        while (pending.TryDequeue(out var parent))
        {
            foreach (var child in children[parent.ProcessId])
            {
                if (ProcessTreeEdgeEligibility.Evaluate(parent.ProcessId, parent.StartedAt, child).Decision ==
                    ProcessTreeEdgeDecision.Eligible && protectedIds.Add(child.ProcessId))
                    pending.Enqueue(child);
            }
        }
        return protectedIds;
    }

    private static bool IsWorkerOwner(string ownerId)
    {
        // Planner samples append a suffix to the goal:task owner.
        var parts = ownerId.Split(':', 3);
        return parts.Length >= 2 && Guid.TryParseExact(parts[0], "N", out _) &&
            Guid.TryParseExact(parts[1], "N", out _);
    }

    private static HashSet<int> ProtectedGateProcesses(Dictionary<int, ProcessInspectionRecord> descendants,
        IReadOnlyList<AcceptanceHolderLeaseRecord> leases)
    {
        var protectedIds = new HashSet<int>();
        foreach (var lease in leases)
        {
            if (lease.Holder is not { } holder ||
                !descendants.TryGetValue(holder.ProcessId, out var root) || !Matches(root, holder) ||
                AcceptanceHolderIdentity.Classify(holder.ProcessId, holder.StartedAt, holder.ImagePath) !=
                    SpawnTrackedProcessStatus.LiveMatch)
                continue;

            protectedIds.Add(holder.ProcessId);
            using var job = ProcessOwnerJobReader.Open(lease.JobName);
            var jobMatches = !job.IsInvalid && ProcessOwnerJobReader.Contains(job, holder.ProcessId);
            foreach (var child in descendants.Values)
            {
                if (jobMatches && ProcessOwnerJobReader.Contains(job, child.ProcessId))
                    protectedIds.Add(child.ProcessId);

                if (child.ParentProcessId == holder.ProcessId &&
                    ProcessTreeEdgeEligibility.Evaluate(holder.ProcessId, holder.StartedAt, child).Decision ==
                        ProcessTreeEdgeDecision.Eligible &&
                    (lease.Custodian is { } custodian ? Matches(child, custodian) :
                        jobMatches && IsLegacyCustodian(child)))
                {
                    protectedIds.Add(child.ProcessId);
                }
            }
        }
        return protectedIds;
    }

    private static bool Matches(ProcessInspectionRecord process, SpawnProcessIdentity identity) =>
        process.ProcessId == identity.ProcessId && process.StartedAt == identity.StartedAt &&
        string.Equals(process.ExecutablePath, identity.ImagePath, StringComparison.OrdinalIgnoreCase);

    // Older leases predate Custodian. The verified job's holder launched this host before
    // entering the job. The internal subcommand is the final argument of that launch.
    private static bool IsLegacyCustodian(ProcessInspectionRecord process) =>
        process.CommandLine?.TrimEnd().EndsWith(" " + AcceptanceJobCustodianHost.Subcommand,
            StringComparison.Ordinal) == true;
}
