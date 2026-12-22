namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class CaptureLimitStop(bool enabled) : IDisposable
{
    private const int AcceptingStops = 0;
    private const int LimitReached = 1;
    private const int TimeoutSelected = 2;

    private readonly CancellationTokenSource? _source = enabled ? new CancellationTokenSource() : null;
    private int _state;

    public Action? OnLimitReached => _source is null ? null : Stop;
    public CancellationToken Token => _source?.Token ?? CancellationToken.None;
    public bool Stopped => Volatile.Read(ref _state) == LimitReached;

    // Diagnostics keep the host alive past its deadline. A cap notification from that
    // interval can arrive after termination, so the timeout decision is final.
    internal bool TrySelectTimeout() =>
        Interlocked.CompareExchange(ref _state, TimeoutSelected, AcceptingStops) == AcceptingStops;

    private void Stop()
    {
        if (Interlocked.CompareExchange(ref _state, LimitReached, AcceptingStops) != AcceptingStops)
            return;

        try { _source?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose() => _source?.Dispose();
}
