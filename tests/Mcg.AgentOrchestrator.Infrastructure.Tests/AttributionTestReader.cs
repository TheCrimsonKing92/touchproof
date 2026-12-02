namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

internal sealed class AttributionTestReader : HostAttributionSampler.INativeReader
{
    internal Dictionary<long, HostAttributionSampler.GroupReading> Groups { get; } = [];
    internal HostAttributionCounters Host { get; set; } = new(0, 0, null, 0, 0);
    internal HostAttributionCounters Conductor { get; set; } = HostAttributionCounters.Zero;

    public HostAttributionCounters ReadHost() => Host;

    public HostAttributionCounters ReadConductor() => Conductor;

    public HostAttributionSampler.GroupReading ReadGroup(ProcessOwnerRegistration entry) =>
        entry.Final is { } final
            ? new(new(final.CpuTicks, 0, final.ProcessesCreated, final.ReadBytes, final.WriteBytes), default, false, true)
            : Groups[entry.Id];
}
