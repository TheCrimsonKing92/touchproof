using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    string StdoutPath, string StderrPath, int Attempt);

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
    internal const int LeaseOpenAttempts = 40;

    internal SystemConductorSupervisorHandoffSeam(string directory, Action<int>? leaseRetryDelay = null)
    {
        _leaseRetryDelay = leaseRetryDelay;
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
        ConductorLoopHandoff.StopFailedSuccessor(identity);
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
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value));
        File.Move(temporary, path, overwrite: true);
    }

    private sealed record LeaseOwner(ConductorSupervisorProcessIdentity Process,
        ConductorSupervisorBuildIdentity Build);
}
