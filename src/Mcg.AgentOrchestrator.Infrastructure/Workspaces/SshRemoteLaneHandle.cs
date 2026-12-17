namespace Mcg.AgentOrchestrator.Infrastructure;

internal interface IRemoteLaneIgnoredTrxSource
{
    IReadOnlyList<string> IgnoredTrx { get; }
}

internal sealed class SshRemoteLaneHandle : IRemoteLaneHandle, IRemoteLaneAttemptDiagnosticsSource,
    IRemoteLaneQueuedJobCancellation, IRemoteLaneLeaseEvidenceSource, IRemoteLaneIgnoredTrxSource
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _stop = new();
    private DateTimeOffset? _heartbeat;
    private DateTimeOffset? _queuedAliveAt;
    private readonly RemoteLaneQueuedLiveness? _liveness;
    private RemoteLaneResult? _result;
    private Exception? _fault;
    private readonly string _staging, _remote;
    private readonly string _jobBaseName, _queueTarget;
    private bool _jobFinished;
    private bool _hasStartedExecution;
    internal Task<bool>? QueuedJobCancellation { get; private set; }
    private readonly TimeProvider _clock;
    private readonly Func<string[], string, TimeSpan, CancellationToken, Task<GoalAcceptanceVerifier.CommandResult>> _transport;
    private int _failedPollCount;
    private readonly List<TimeSpan> _pollDurations = new();
    private long? _inFlightPollTimestamp;
    private RemoteLanePollEvidence? _lastPoll;
    private DateTimeOffset? _failureStreakStartedAt;
    private string? _lastState;
    private System.Text.Json.JsonElement? _lastStatus;
    private readonly List<string> _ignoredTrx = new();
    private (long ObservedAt, TimeSpan Elapsed)? _execution;
    private TimeSpan? _terminalElapsed;
    private RemoteLaneStep? _lastFailedPoll;
    private readonly List<RemoteLaneStep> _fetches = new();
    internal Task PollLoop { get; }
    public bool HasStartedExecution { get { lock (_sync) return _hasStartedExecution; } }
    public DateTimeOffset? NewestHeartbeat { get { lock (_sync) return LatestRenewal; } }
    public IReadOnlyList<string> IgnoredTrx { get { lock (_sync) return _ignoredTrx.ToArray(); } }
    private DateTimeOffset? LatestRenewal => _heartbeat is null || _queuedAliveAt > _heartbeat ? _queuedAliveAt : _heartbeat;
    public TimeSpan? ExecutionElapsed
    {
        get
        {
            lock (_sync)
                return _terminalElapsed ?? ElapsedSinceFirstStatus();
        }
    }

    public RemoteLaneResult? TryGetResult()
    {
        lock (_sync)
        {
            if (_fault is not null) throw _fault;
            return _result;
        }
    }
    public void Abandon() => _stop.Cancel();
    public void RequestQueuedJobCancellation()
    {
        lock (_sync)
        {
            if (_jobFinished || QueuedJobCancellation is not null) return;
            QueuedJobCancellation = Task.Run(async () =>
            {
                try
                {
                    using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await File.WriteAllTextAsync(Path.Combine(_staging, "cancel.txt"), "", bound.Token).ConfigureAwait(false);
                    var copy = await _transport([SshRemoteLaneExecutor.ScpPath, "-o", "BatchMode=yes", "cancel.txt", _queueTarget + _jobBaseName + ".cancel"],
                        _staging, TimeSpan.FromSeconds(30), bound.Token).WaitAsync(bound.Token).ConfigureAwait(false);
                    return copy.ExitCode == 0 && !copy.TimedOut;
                }
                catch (Exception) { return false; /* Best effort; preserve cancellation. */ }
            });
        }
    }

    public async Task<TimeSpan?> ReadCanceledExecutionElapsedAsync()
    {
        // AbandonAll may already own cleanup. The marker request is idempotent and the receipt read
        // has its own bound because the normal result poller has already been stopped.
        RequestQueuedJobCancellation();
        Task<bool>? cancellation;
        lock (_sync)
        {
            if (_jobFinished && _terminalElapsed is { } elapsed) return elapsed;
            cancellation = QueuedJobCancellation;
        }

        var receipt = ReserveFetchName(_staging, []).Path;
        var remoteReceipt = _queueTarget + "taken/" + _jobBaseName + ".execution.json";
        var timeout = TimeSpan.FromSeconds(10);
        using var bound = new CancellationTokenSource(timeout);
        try
        {
            if (cancellation is not null && !await cancellation.WaitAsync(bound.Token).ConfigureAwait(false)) return null;
            while (true)
            {
                var copy = await _transport([SshRemoteLaneExecutor.ScpPath, "-o", "BatchMode=yes", remoteReceipt, Path.GetFileName(receipt)],
                    _staging, timeout, bound.Token).WaitAsync(bound.Token).ConfigureAwait(false);
                if (copy.ExitCode == 0 && !copy.TimedOut && SshRemoteLaneStatus.Read(receipt) is { } status)
                    return status.ReadExecutionDuration("seconds");
                await Task.Delay(TimeSpan.FromMilliseconds(500), bound.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { return null; /* Preserve cancellation if the executor cannot supply timing. */ }
        finally
        {
            try { File.Delete(receipt); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public RemoteLaneHandleDiagnostics Snapshot()
    {
        lock (_sync) return TakeSnapshot();
    }

    public RemoteLaneLeaseVerdict EvaluateLease(DateTimeOffset heartbeat, TimeSpan lease)
    {
        lock (_sync)
        {
            var verdict = RemoteLaneLeaseRule.Decide(heartbeat, LatestRenewal, _lastPoll, _failureStreakStartedAt,
                _jobFinished || _fault is not null, lease);
            return verdict.Expired ? verdict with { Snapshot = TakeSnapshot() } : verdict;
        }
    }

    // Caller holds _sync.
    private RemoteLaneHandleDiagnostics TakeSnapshot()
    {
        var (median, maximum) = RemoteLaneLeaseRule.PollDurations(_pollDurations);
        var inFlight = _inFlightPollTimestamp is { } started ? _clock.GetElapsedTime(started).TotalMilliseconds : (double?)null;
        var count = _pollDurations.Count;
        return new(new(count, _failedPollCount, _lastState, _heartbeat, _lastFailedPoll, _liveness?.Summary(),
            count, median, maximum, inFlight),
            _fetches.ToArray(), _lastStatus);
    }

    internal SshRemoteLaneHandle(RemoteLaneRequest request, RemoteLaneExecutorEntry entry, string staging,
        string shortSha, string laneKey, TimeProvider clock,
        Func<string[], string, TimeSpan, CancellationToken, Task<GoalAcceptanceVerifier.CommandResult>> transport,
        TimeSpan pollInterval, Action<SshPollObservation>? onPollCompleted,
        AcceptanceArtifactOwnerRecord.Owner? owner = null, bool startPolling = true)
    {
        _staging = staging;
        _jobBaseName = $"{request.AttemptId}-{laneKey}";
        _queueTarget = $"{entry.RunnerAlias}:{entry.RunRoot}/queue/";
        _remote = $"{entry.RunnerAlias}:{entry.RunRoot}/results/{shortSha}/{laneKey}/";
        _clock = clock;
        _transport = transport;
        _liveness = entry.OccupancyProbe ? new($"{request.AttemptId}-{laneKey}", clock.GetUtcNow()) : null;
        if (!startPolling)
        {
            PollLoop = Task.CompletedTask;
            return;
        }
        PollLoop = Task.Run(async () =>
        {
            var remote = _remote;
            string? previousHeartbeat = null;
            async Task ProbeQueueAsync(string folder, bool siblingStatus = false)
            {
                var liveness = _liveness;
                if (liveness is null) return;
                var now = clock.GetUtcNow();
                bool recoverFromSibling;
                lock (_sync)
                {
                    recoverFromSibling = siblingStatus && _heartbeat is not null;
                    if (!recoverFromSibling && !liveness.ShouldProbe(now)) return;
                }
                var state = await RemoteLaneQueuedLiveness.ReadAsync(transport, entry, folder, staging, _stop.Token).ConfigureAwait(false);
                lock (_sync)
                {
                    var aliveAt = recoverFromSibling
                        ? liveness.ObserveSiblingStatus(state, clock.GetUtcNow())
                        : liveness.Observe(state, now);
                    if (aliveAt is not null) _queuedAliveAt = aliveAt;
                }
            }
            try
            {
                for (var index = 1; ; index++)
                {
                    _stop.Token.ThrowIfCancellationRequested();
                    var folder = Path.Combine(staging, $"poll-{index}-{Guid.NewGuid():N}");
                    Directory.CreateDirectory(folder);
                    RemoteLanePollEvidence? completedPoll = null;
                    try
                    {
                        _stop.Token.ThrowIfCancellationRequested();
                        var pollStartedAt = clock.GetUtcNow();
                        var pollTimestamp = clock.GetTimestamp();
                        lock (_sync) _inFlightPollTimestamp = pollTimestamp;
                        var poll = await transport([SshRemoteLaneExecutor.ScpPath, "-o", "BatchMode=yes",
                            remote + "status.json", remote + "heartbeat.txt", Path.GetFileName(folder)], staging,
                            TimeSpan.FromMinutes(2), _stop.Token).ConfigureAwait(false);
                        var pollEndedAt = clock.GetUtcNow();
                        var duration = clock.GetElapsedTime(pollTimestamp);
                        var failed = poll.ExitCode != 0 || poll.TimedOut;
                        completedPoll = new(pollStartedAt, pollEndedAt, failed);
                        var pollStep = RemoteLaneDiagnosticFiles.Step(staging, "poll", poll.ExitCode, poll.TimedOut,
                            pollStartedAt, pollEndedAt, poll.Output, poll.Stderr);
                        lock (_sync)
                        {
                            _inFlightPollTimestamp = null;
                            _pollDurations.Add(duration);
                            if (failed) { _failedPollCount++; _lastFailedPoll = pollStep; }
                        }
                        _stop.Token.ThrowIfCancellationRequested();
                        if (failed) { await ProbeQueueAsync(folder).ConfigureAwait(false); continue; }
                        var status = SshRemoteLaneStatus.Read(Path.Combine(folder, "status.json"));
                        var statusAttemptId = status?.String("attemptId");
                        if (status is not null)
                        {
                            var ignored = statusAttemptId == request.AttemptId && request.Kind != "build-check"
                                ? status.IgnoredTrx()
                                : [];
                            lock (_sync)
                            {
                                _lastStatus = status.Fields;
                                _lastState = status.String("state");
                                foreach (var name in ignored)
                                    if (!_ignoredTrx.Contains(name)) _ignoredTrx.Add(name);
                            }
                        }
                        if (status is null || statusAttemptId != request.AttemptId)
                        {
                            // A sibling can replace status in the shared results folder after our first heartbeat.
                            // That prevents heartbeat attribution while the own-heartbeat latch blocks the ordinary queue probe.
                            await ProbeQueueAsync(folder, siblingStatus: !string.IsNullOrEmpty(statusAttemptId)).ConfigureAwait(false);
                            continue;
                        }
                        // Only this attempt's runner status can establish execution.
                        var state = status.String("state");
                        lock (_sync)
                        {
                            // Terminal jobs need no cancellation, even if fetching their results fails.
                            _jobFinished = state is "completed" or "failed" or "cancelled";
                            _hasStartedExecution |= state is "running" or "completed";
                            if (_jobFinished)
                                _terminalElapsed = status.ReadExecutionDuration("seconds") ?? ElapsedSinceFirstStatus();
                            else if (_execution is null && state is ("preparing" or "building" or "running"))
                                _execution = (clock.GetTimestamp(), status.ReadExecutionDuration("elapsedSeconds") ?? TimeSpan.Zero);
                        }
                        string? observedHeartbeat = null;
                        try { observedHeartbeat = File.ReadAllText(Path.Combine(folder, "heartbeat.txt")); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        lock (_sync)
                        {
                            if (!string.IsNullOrEmpty(observedHeartbeat) && observedHeartbeat != previousHeartbeat)
                            {
                                var now = clock.GetUtcNow();
                                if (_heartbeat is null) _liveness?.OwnHeartbeatSeen(now);
                                _heartbeat = now;
                                previousHeartbeat = observedHeartbeat;
                            }
                            PublishPoll();
                        }
                        if (state == "failed") throw new RemoteLaneTransportException(status.String("error"));
                        if (state == "cancelled") throw new RemoteLaneTransportException(string.IsNullOrEmpty(status.String("error")) ? "remote job cancelled" : $"remote job cancelled: {status.String("error")}");
                        if (state != "completed") continue;
                        var (code, names) = request.Kind == "build-check" ? status.BuildCheckCompletion() : status.Completion();
                        var slotTimingNames = request.Kind == "build-check" ? [] : status.SlotTimingNames();
                        _stop.Token.ThrowIfCancellationRequested();
                        DateTimeOffset startedAt;
                        var paths = names.Select(name => Path.Combine(staging, name)).ToArray();
                        var temporaryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        try
                        {
                            for (var resultIndex = 0; resultIndex < names.Length; resultIndex++)
                            {
                                // scp needs a short local path; .NET can publish the full TRX name.
                                var (localName, temporaryPath) = ReserveFetchName(staging, temporaryPaths);

                                startedAt = clock.GetUtcNow();
                                var fetch = await transport([SshRemoteLaneExecutor.ScpPath, "-o", "BatchMode=yes",
                                    remote + names[resultIndex], localName], staging,
                                    TimeSpan.FromMinutes(2), _stop.Token).ConfigureAwait(false);
                                var fetchStep = RemoteLaneDiagnosticFiles.Step(staging, $"fetch-{resultIndex + 1}",
                                    fetch.ExitCode, fetch.TimedOut, startedAt, clock.GetUtcNow(), fetch.Output, fetch.Stderr);
                                lock (_sync) _fetches.Add(fetchStep);
                                _stop.Token.ThrowIfCancellationRequested();
                                if (fetch.ExitCode != 0 || fetch.TimedOut || !File.Exists(temporaryPath))
                                    throw FetchFailure(fetch);
                                try { File.Move(temporaryPath, paths[resultIndex], overwrite: true); }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                { throw FetchFailure(fetch); }
                                if (owner is not null)
                                    AcceptanceArtifactOwnerRecord.Publish(owner, paths[resultIndex]);
                            }
                            for (var timingIndex = 0; timingIndex < slotTimingNames.Length; timingIndex++)
                            {
                                _stop.Token.ThrowIfCancellationRequested();
                                var destination = Path.Combine(staging, slotTimingNames[timingIndex]);
                                var stepName = $"fetch-slot-timing-{timingIndex + 1}";
                                startedAt = clock.GetUtcNow();
                                GoalAcceptanceVerifier.CommandResult? fetch = null;
                                try
                                {
                                    // Completed executors stop heartbeating. Optional transfers must leave
                                    // time to publish the TRX result before the coordinator's lease expires.
                                    var remaining = NewestHeartbeat is { } heartbeat
                                        ? TimeSpan.FromSeconds(entry.LeaseSeconds) - (startedAt - heartbeat) - TimeSpan.FromSeconds(5)
                                        : TimeSpan.Zero;
                                    var fetchBound = remaining < TimeSpan.FromMinutes(2) ? remaining : TimeSpan.FromMinutes(2);
                                    if (fetchBound <= TimeSpan.Zero)
                                        throw new RemoteLaneTransportException("slot-timing-fetch-skipped: insufficient-lease-budget");
                                    var (localName, temporaryPath) = ReserveFetchName(staging, temporaryPaths);
                                    fetch = await transport([SshRemoteLaneExecutor.ScpPath, "-o", "BatchMode=yes",
                                        remote + slotTimingNames[timingIndex], localName], staging,
                                        fetchBound, _stop.Token).ConfigureAwait(false);
                                    _stop.Token.ThrowIfCancellationRequested();
                                    if (fetch.ExitCode != 0 || fetch.TimedOut || !File.Exists(temporaryPath))
                                        throw FetchFailure(fetch);
                                    File.Move(temporaryPath, destination, overwrite: true);
                                    var step = RemoteLaneDiagnosticFiles.Step(staging, stepName,
                                        fetch.ExitCode, fetch.TimedOut, startedAt, clock.GetUtcNow(), fetch.Output, fetch.Stderr);
                                    lock (_sync) _fetches.Add(step);
                                }
                                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { throw; }
                                catch (Exception ex)
                                {
                                    var step = RemoteLaneDiagnosticFiles.Step(staging, stepName, fetch?.ExitCode,
                                        fetch?.TimedOut == true || ex is OperationCanceledException,
                                        startedAt, clock.GetUtcNow(), fetch?.Output ?? "",
                                        string.IsNullOrEmpty(fetch?.Stderr) ? ex.Message : fetch.Stderr, failed: true);
                                    lock (_sync) _fetches.Add(step);
                                    // Optional timing must not fail a completed lane or leave partial timing behind.
                                    try { File.Delete(destination); }
                                    catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException) { }
                                }
                                _stop.Token.ThrowIfCancellationRequested();
                            }
                        }
                        finally
                        {
                            foreach (var temporaryPath in temporaryPaths)
                            {
                                try { File.Delete(temporaryPath); }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                            }
                        }
                        lock (_sync) _result = request.Kind == "build-check" ? status.BuildCheckResult(code, paths) : status.Result(code, paths);
                        return;
                    }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                    catch (Exception ex) { lock (_sync) _fault = ex; return; }
                    finally
                    {
                        lock (_sync)
                        {
                            _inFlightPollTimestamp = null;
                            // Polls without an attributable status can have a queue observation.
                            PublishPoll();
                        }
                        try { RecursiveDirectoryRemoval.Delete(folder); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        onPollCompleted?.Invoke(new(index, folder));
                        // Pacing has no bearing on the lease; only the injected coordinator clock does.
                        if (!_stop.IsCancellationRequested && _result is null && _fault is null)
                            await Task.Delay(pollInterval, _stop.Token).ConfigureAwait(false);
                    }

                    // Caller holds _sync and has applied the heartbeat or queue observation.
                    void PublishPoll()
                    {
                        if (completedPoll is not { } evidence) return;
                        _lastPoll = evidence;
                        _failureStreakStartedAt = evidence.Failed ? _failureStreakStartedAt ?? evidence.EndedAt : null;
                        completedPoll = null;
                    }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex) { lock (_sync) _fault = ex; }
        });
    }

    // Caller holds _sync. Host monotonic time extends the runner's elapsed sample without comparing clocks.
    private TimeSpan? ElapsedSinceFirstStatus()
    {
        if (_execution is not { } start) return null;
        try { return start.Elapsed + _clock.GetElapsedTime(start.ObservedAt); }
        catch (OverflowException) { return null; }
    }

    private static (string Name, string Path) ReserveFetchName(string staging, HashSet<string> temporaryPaths)
    {
        string name, path;
        do
        {
            name = $"f-{Guid.NewGuid().ToString("N")[..8]}.part";
            path = Path.Combine(staging, name);
        } while (Path.Exists(path) || !temporaryPaths.Add(path));
        return (name, path);
    }

    public async Task<RemoteLaneRunnerLogCapture> CaptureRunnerLogAsync(CancellationToken cancellationToken)
    {
        var temporaryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var startedAt = _clock.GetUtcNow();
        GoalAcceptanceVerifier.CommandResult? capture = null;
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(TimeSpan.FromSeconds(30));
            var (name, path) = ReserveFetchName(_staging, temporaryPaths);
            capture = await _transport([SshRemoteLaneExecutor.ScpPath, "-o", "BatchMode=yes", _remote + "runner.log", name],
                _staging, TimeSpan.FromSeconds(30), bound.Token).WaitAsync(bound.Token).ConfigureAwait(false);
            if (capture.ExitCode != 0 || capture.TimedOut || !File.Exists(path))
                return FailedCapture(capture);
            // Scan incrementally, retaining at most 200 bounded line tails even for an oversized line.
            var lines = new Queue<System.Text.StringBuilder>();
            var current = new System.Text.StringBuilder();
            var sawCarriageReturn = false;
            using var reader = new StreamReader(path);
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), bound.Token).ConfigureAwait(false)) != 0)
            {
                for (var index = 0; index < count; index++)
                {
                    var ch = buffer[index];
                    if (ch == '\n' && sawCarriageReturn) { sawCarriageReturn = false; continue; }
                    sawCarriageReturn = ch == '\r';
                    if (ch is '\r' or '\n')
                    {
                        if (current.Length > RemoteLaneDiagnosticFiles.MaxBytes)
                            current.Remove(0, current.Length - RemoteLaneDiagnosticFiles.MaxBytes);
                        lines.Enqueue(current); current = new();
                        if (lines.Count > 200) lines.Dequeue();
                    }
                    else current.Append(ch);
                }
                if (current.Length > RemoteLaneDiagnosticFiles.MaxBytes)
                    current.Remove(0, current.Length - RemoteLaneDiagnosticFiles.MaxBytes);
            }
            if (current.Length > 0) { lines.Enqueue(current); if (lines.Count > 200) lines.Dequeue(); }
            bound.Token.ThrowIfCancellationRequested();
            var tailPath = RemoteLaneDiagnosticFiles.WriteTail(_staging, "runner-tail.log",
                string.Join(Environment.NewLine, lines) + Environment.NewLine);
            return tailPath is null ? FailedCapture(capture) : new(tailPath);
        }
        catch (Exception ex)
        {
            return new(null, RemoteLaneDiagnosticFiles.Step(_staging, "runner-log", capture?.ExitCode,
                capture?.TimedOut == true || ex is OperationCanceledException, startedAt, _clock.GetUtcNow(),
                capture?.Output ?? "", capture?.Stderr ?? ex.Message, failed: true));
        }
        finally
        {
            foreach (var path in temporaryPaths)
                try { File.Delete(path); } catch (Exception) { }
        }

        RemoteLaneRunnerLogCapture FailedCapture(GoalAcceptanceVerifier.CommandResult result) => new(null,
            RemoteLaneDiagnosticFiles.Step(_staging, "runner-log", result.ExitCode, result.TimedOut,
                startedAt, _clock.GetUtcNow(), result.Output, result.Stderr, failed: true));
    }

    private static RemoteLaneTransportException FetchFailure(GoalAcceptanceVerifier.CommandResult fetch)
    {
        var error = (string.IsNullOrEmpty(fetch.Stderr) ? fetch.Output : fetch.Stderr).Trim();
        var tail = error.Length > 2048 ? error[^2048..] : error;
        return new($"result-fetch-failed exit={fetch.ExitCode} timedOut={fetch.TimedOut} stderr={tail}");
    }
}
