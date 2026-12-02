namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

internal sealed class HostAttributionTestClock : TimeProvider
{
    private TimeSpan _elapsed;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + _elapsed;
    public override long GetTimestamp() => _elapsed.Ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    internal void Advance(TimeSpan elapsed) => _elapsed += elapsed;
}
