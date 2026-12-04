namespace Mcg.AgentOrchestrator.Infrastructure;

internal readonly record struct HostAttributionCounters(
    ulong? CpuTicks, ulong? CommittedBytes, ulong? ProcessesCreated, ulong? ReadBytes, ulong? WriteBytes)
{
    internal static readonly HostAttributionCounters Zero = new(0, 0, 0, 0, 0);

    internal HostAttributionMeters Since(HostAttributionCounters previous, long elapsedTicks) => new(
        elapsedTicks > 0 && Delta(CpuTicks, previous.CpuTicks) is { } cpu
            ? (ulong)(cpu * 1000.0 / elapsedTicks) : null,
        CommittedBytes,
        Delta(ProcessesCreated, previous.ProcessesCreated),
        Delta(ReadBytes, previous.ReadBytes),
        Delta(WriteBytes, previous.WriteBytes));

    internal HostAttributionCounters Add(HostAttributionCounters other) => new(
        CpuTicks + other.CpuTicks, CommittedBytes + other.CommittedBytes, ProcessesCreated + other.ProcessesCreated,
        ReadBytes + other.ReadBytes, WriteBytes + other.WriteBytes);

    private static ulong? Delta(ulong? value, ulong? before) =>
        value is { } after && before is { } baseline && after >= baseline ? after - baseline : null;
}
