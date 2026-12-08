namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum RemoteLaneExecution { None, Remote, Local }

// One accepted assignment and one deciding execution. A deadline only opens local admission.
internal sealed class RemoteLaneTakeover(TimeProvider clock, TimeSpan hardTimeout,
    Action<string, DateTimeOffset, TimeSpan, string> emit, CancellationToken token)
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _remote = CancellationTokenSource.CreateLinkedTokenSource(token);
    private readonly CancellationTokenSource _local = CancellationTokenSource.CreateLinkedTokenSource(token);
    private readonly long _assigned = clock.GetTimestamp();
    private readonly DateTimeOffset _assignedAt = clock.GetUtcNow();
    private TimeSpan _deadline;
    private long? _localStarted;
    private int _winner;
    private bool _remoteFinished;
    private bool _remoteStartObserved;
    private bool _remoteResultObserved;
    private Task? _remoteCancellation, _localCancellation;

    internal DateTimeOffset AssignedAt => _assignedAt;
    internal TimeSpan Elapsed => clock.GetElapsedTime(_assigned);
    internal CancellationToken RemoteToken => _remote.Token;
    internal CancellationToken LocalToken => _local.Token;
    internal RemoteLaneExecution Winner => (RemoteLaneExecution)Volatile.Read(ref _winner);
    internal bool LocalStarted { get { lock (_gate) return _localStarted.HasValue; } }

    internal void SetDeadline(TimeSpan deadline)
    {
        lock (_gate) _deadline = deadline;
        Report("remote-lane-deadline", RemoteLaneExecution.Remote);
    }

    internal bool TryStartLocal()
    {
        lock (_gate)
        {
            if (_remoteFinished || Winner != RemoteLaneExecution.None || _localStarted.HasValue ||
                _deadline <= TimeSpan.Zero || Elapsed < _deadline || Elapsed >= hardTimeout)
                return false;
            _localStarted = clock.GetTimestamp();
            Report("remote-lane-takeover", RemoteLaneExecution.Local);
            return true;
        }
    }

    internal bool TryDecide(RemoteLaneExecution execution, TimeSpan? executionElapsed = null)
    {
        lock (_gate)
        {
            if (Interlocked.CompareExchange(ref _winner, (int)execution, 0) != 0) return false;
            Report("remote-lane-decided", execution, executionElapsed);
            if (execution == RemoteLaneExecution.Local && !_remoteFinished)
                _remoteCancellation = Cancel(_remote, RemoteLaneExecution.Remote);
            else if (execution == RemoteLaneExecution.Remote && _localStarted.HasValue)
                _localCancellation = Cancel(_local, RemoteLaneExecution.Local);
            return true;
        }
    }

    internal void Report(string phase, RemoteLaneExecution execution, TimeSpan? executionElapsed = null)
    {
        lock (_gate)
        {
            var elapsed = executionElapsed ?? (execution == RemoteLaneExecution.Local && _localStarted is { } started
                ? clock.GetElapsedTime(started) : Elapsed);
            var fields = $"execution={Name(execution)} winner={Name(Winner)} deadline_at={_assignedAt + _deadline:O}";
            emit(phase, clock.GetUtcNow(), elapsed, fields);
        }
    }

    internal void ReportRemoteCompletion()
    {
        lock (_gate)
        {
            if (_remoteResultObserved) return;
            _remoteResultObserved = true;
            Report("remote-lane-complete", RemoteLaneExecution.Remote);
        }
    }

    internal void ReportRemoteStart()
    {
        lock (_gate)
        {
            if (_remoteStartObserved || Winner == RemoteLaneExecution.Local) return;
            _remoteStartObserved = true;
            Report(AcceptanceGateLaneProgress.RemoteStartedPhase, RemoteLaneExecution.Remote);
        }
    }

    internal void ReleaseRemote()
    {
        lock (_gate)
        {
            _remoteFinished = true;
            Release(_remote, _remoteCancellation);
            if (!_localStarted.HasValue) Release(_local, null);
        }
    }

    internal void ReleaseLocal()
    {
        lock (_gate) Release(_local, _localCancellation);
    }

    private Task Cancel(CancellationTokenSource loser, RemoteLaneExecution execution)
    {
        Report("remote-lane-cancelled", execution);
        var cancellation = loser.CancelAsync();
        Observe(cancellation);
        return cancellation;
    }

    private static void Release(CancellationTokenSource execution, Task? cancellation)
    {
        if (cancellation is null) execution.Dispose();
        else Observe(DisposeAsync(execution, cancellation));
        static async Task DisposeAsync(CancellationTokenSource source, Task stopping)
        {
            try { await stopping.ConfigureAwait(false); }
            finally { source.Dispose(); }
        }
    }

    internal static void Observe(Task task) => _ = task.ContinueWith(completed => { _ = completed.Exception; },
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static string Name(RemoteLaneExecution execution) => execution switch
    {
        RemoteLaneExecution.Local => "local",
        RemoteLaneExecution.Remote => "remote",
        _ => "none"
    };
}
