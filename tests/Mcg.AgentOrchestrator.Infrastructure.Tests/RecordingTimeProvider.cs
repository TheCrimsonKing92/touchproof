internal sealed class RecordingTimeProvider : TimeProvider
{
    private long _currentTicks;
    private DateTimeOffset _utcNow = new(2026, 7, 21, 0, 0, 0, TimeSpan.Zero);

    public List<TimeSpan> Delays { get; } = [];

    public Action<TimeSpan>? DelayRequested { get; set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _currentTicks;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        _currentTicks += delay.Ticks;
        _utcNow += delay;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            Advance(dueTime);
            Delays.Add(dueTime);
            DelayRequested?.Invoke(dueTime);
        }

        callback(state);
        return CompletedTimer.Instance;
    }

    private sealed class CompletedTimer : ITimer
    {
        public static readonly CompletedTimer Instance = new();

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
