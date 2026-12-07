namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class GateHeartbeatRuntime
{
    private readonly GateHeartbeatContext _context;
    private readonly int _processId;
    private readonly string _stdoutPath;
    private readonly string _stderrPath;
    private readonly TimeSpan _timeout;
    private readonly Action<AcceptanceGateProgress>? _progressSink;
    private readonly TimeSpan _progressInterval;
    private readonly Action<GateHeartbeatSnapshot>? _runningObserver;
    private readonly bool _suppressDiagnosticCaptures;
    private readonly GateReplayReceipt? _replayReceipt;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastProgressAt;
    private DateTimeOffset _lastProgressEmittedAt = DateTimeOffset.MinValue;
    private long _lastOutputBytes = -1;
    private DateTimeOffset? _lastRunningObservedAt;
    private DateTimeOffset? _lastRunningProgressAt;

    public GateHeartbeatRuntime(
        GateHeartbeatContext context,
        int processId,
        string stdoutPath,
        string stderrPath,
        TimeSpan timeout,
        Action<AcceptanceGateProgress>? progressSink = null,
        TimeSpan? progressInterval = null,
        Action<GateHeartbeatSnapshot>? runningObserver = null,
        bool suppressDiagnosticCaptures = false,
        GateReplayReceipt.Launch? replayLaunch = null)
    {
        _context = context;
        _processId = processId;
        _stdoutPath = stdoutPath;
        _stderrPath = stderrPath;
        _timeout = timeout;
        _progressSink = progressSink;
        _progressInterval = progressInterval ?? TimeSpan.FromSeconds(30);
        _runningObserver = runningObserver;
        _suppressDiagnosticCaptures = suppressDiagnosticCaptures;
        _replayReceipt = suppressDiagnosticCaptures ? null : replayLaunch?.Bind(context, stdoutPath, stderrPath);
        _lastProgressAt = _startedAt;
    }

    public void WriteRunning(bool emitProgress)
    {
        var snapshot = BuildSnapshot("running", childPid: _processId);
        _lastRunningObservedAt = snapshot.LastObservedAt;
        _lastRunningProgressAt = snapshot.LastProgressAt;
        GateHeartbeatArtifacts.TryWrite(_context.HeartbeatPath, snapshot);
        MirrorToStableSlot(snapshot);
        if (emitProgress || snapshot.LastObservedAt - _lastProgressEmittedAt >= _progressInterval)
        {
            _lastProgressEmittedAt = snapshot.LastObservedAt;
            _progressSink?.Invoke(ToProgress(snapshot));
        }
        _runningObserver?.Invoke(snapshot);
    }

    public void WriteFinal(string state, int? childPid, int? exitCode)
    {
        var snapshot = BuildSnapshot(state, childPid, exitCode) with
        {
            PreStopObservedAt = _lastRunningObservedAt,
            PreStopProgressAt = _lastRunningProgressAt
        };
        GateHeartbeatArtifacts.TryWrite(_context.HeartbeatPath, snapshot);
        if (_context.StableSlotHeartbeatPath is { } stableSlotPath)
        {
            GateHeartbeatArtifacts.TryDelete(stableSlotPath);
        }
    }

    // Mirror only the live beat. WriteFinal removes this run's uniquely keyed mirror, leaving any
    // concurrent sibling visible and preventing completed state from accumulating indefinitely.
    private void MirrorToStableSlot(GateHeartbeatSnapshot snapshot)
    {
        if (_context.StableSlotHeartbeatPath is { } stableSlotPath)
        {
            GateHeartbeatArtifacts.TryWrite(stableSlotPath, snapshot);
        }
    }

    private GateHeartbeatSnapshot BuildSnapshot(string state, int? childPid, int? exitCode = null)
    {
        var now = DateTimeOffset.UtcNow;
        var stdoutBytes = TryGetLength(_stdoutPath);
        var stderrBytes = TryGetLength(_stderrPath);
        var outputBytes = stdoutBytes + stderrBytes;
        if (outputBytes != _lastOutputBytes)
        {
            _lastOutputBytes = outputBytes;
            _lastProgressAt = now;
        }

        return new GateHeartbeatSnapshot(
            _context.GoalId,
            _context.Phase,
            _context.CurrentTarget,
            _context.SlotIndex,
            _processId,
            childPid,
            state,
            _startedAt,
            now,
            _lastProgressAt,
            stdoutBytes,
            stderrBytes,
            outputBytes,
            _suppressDiagnosticCaptures ? null : _context.CommandLine,
            exitCode,
            _suppressDiagnosticCaptures ? null : _stdoutPath,
            _suppressDiagnosticCaptures ? null : _stderrPath, RunClass: _context.RunClass, RunId: _context.RunId,
            ReplayReceipt: _replayReceipt);
    }

    private AcceptanceGateProgress ToProgress(GateHeartbeatSnapshot snapshot) =>
        new(
            snapshot.GoalId,
            snapshot.Phase,
            snapshot.CurrentTarget,
            snapshot.SlotIndex,
            snapshot.ProcessId,
            snapshot.ChildPid,
            snapshot.StartedAt,
            snapshot.LastObservedAt,
            snapshot.LastProgressAt,
            Positive(snapshot.LastObservedAt - snapshot.StartedAt),
            snapshot.OutputBytes,
            _context.HeartbeatPath);

    private static long TryGetLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0L;
        }
        catch
        {
            return 0L;
        }
    }

    private static TimeSpan Positive(TimeSpan value) =>
        value < TimeSpan.Zero ? TimeSpan.Zero : value;
}

// Check mirrors cover individual processes. This heartbeat covers the train verifier's lifetime.
internal sealed class MergeTrainOccupancyHeartbeat : IDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private readonly string _path;
    private readonly GateHeartbeatSnapshot _snapshot;
    private readonly Timer _timer;
    private bool _disposed;

    private MergeTrainOccupancyHeartbeat(string path, int slot, string goalId, string runId)
    {
        _path = path;
        var now = DateTimeOffset.UtcNow;
        // The in-process verifier uses the same process identity for both heartbeat roles.
        _snapshot = new(goalId, "merge-train", runId, slot, Environment.ProcessId, Environment.ProcessId,
            "running", now, now, now, 0, 0, 0, RunClass: GateHeartbeatRunClass.Acceptance,
            RunId: runId, OwnerStateDirectory: GateHeartbeatOwner.Current);
        // Publish before the verifier enters so an admitted train cannot start unobserved.
        GateHeartbeatArtifacts.Write(_path, _snapshot);
        _timer = new Timer(_ => Refresh(), null, RefreshInterval, RefreshInterval);
    }

    internal static MergeTrainOccupancyHeartbeat Start(
        DotnetBuildStorageRoot storageRoot, int? slot, string goalId, string runId)
    {
        if (slot is not (>= 0 and < DotnetBuildEnvironmentManager.StableSlotCount))
            throw new InvalidOperationException("A merge-train verifier requires a stable build slot for its occupancy heartbeat.");

        // The train holds the stable-slot lease for the entire verifier call.
        var path = GateHeartbeatArtifacts.GetMergeTrainOccupancyPath(slot.Value, storageRoot);
        return new(path, slot.Value, goalId, runId);
    }

    private void Refresh()
    {
        lock (_gate)
        {
            if (_disposed) return;
            GateHeartbeatArtifacts.TryWrite(_path, _snapshot with { LastObservedAt = DateTimeOffset.UtcNow });
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
            GateHeartbeatArtifacts.TryDelete(_path);
        }
    }
}
