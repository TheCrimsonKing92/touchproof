using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;

internal static class TickPhaseSupport
{
    internal sealed class FixtureClock : TimeProvider
    {
        private long _milliseconds;

        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => _milliseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(_milliseconds);
        public long JanitorialTimestamp() => _milliseconds * Stopwatch.Frequency / TimestampFrequency;
        internal void Advance(int milliseconds) => _milliseconds += milliseconds;
    }
}
