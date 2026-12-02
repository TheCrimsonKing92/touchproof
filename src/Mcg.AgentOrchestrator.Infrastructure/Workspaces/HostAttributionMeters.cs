namespace Mcg.AgentOrchestrator.Infrastructure;

internal readonly record struct HostAttributionMeters(
    ulong? BusyMillicores, ulong? CommittedBytes, ulong? ProcessesCreated, ulong? ReadBytes, ulong? WriteBytes)
{
    internal static readonly HostAttributionMeters Zero = new(0, 0, 0, 0, 0);

    internal HostAttributionMeters Add(HostAttributionMeters other) => new(
        BusyMillicores + other.BusyMillicores, CommittedBytes + other.CommittedBytes,
        ProcessesCreated + other.ProcessesCreated, ReadBytes + other.ReadBytes, WriteBytes + other.WriteBytes);

    internal HostAttributionMeters Remainder(HostAttributionMeters used) => new(
        Floor(BusyMillicores, used.BusyMillicores), Floor(CommittedBytes, used.CommittedBytes),
        Floor(ProcessesCreated, used.ProcessesCreated), Floor(ReadBytes, used.ReadBytes), Floor(WriteBytes, used.WriteBytes));

    internal HostAttributionMeters AtMost(HostAttributionMeters total) => new(
        Cap(BusyMillicores, total.BusyMillicores), Cap(CommittedBytes, total.CommittedBytes),
        Cap(ProcessesCreated, total.ProcessesCreated), Cap(ReadBytes, total.ReadBytes), Cap(WriteBytes, total.WriteBytes));

    private static ulong? Cap(ulong? part, ulong? total) =>
        part is { } value && total is { } bound ? Math.Min(value, bound) : null;

    private static ulong? Floor(ulong? total, ulong? used) =>
        total is { } x && used is { } y ? x >= y ? x - y : 0 : null;
}
