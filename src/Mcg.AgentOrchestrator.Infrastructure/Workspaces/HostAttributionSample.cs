namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record HostAttributionSample(
    DateTimeOffset ObservedAt, int ConductorPid, bool GateRunning, HostAttributionMeters Host,
    IReadOnlyDictionary<string, HostAttributionMeters> Owners)
{
    public string Kind { get; init; } = "attribution";
    public int Version { get; init; } = 1;

    internal const string WorkerModel = "workerModel";
    internal const string WorkerBuildTest = "workerBuildTest";
    internal const string Evidence = "evidence";
    internal const string Repair = "repair";
    internal const string Gate = "gate";
    internal const string Conductor = "conductor";
    internal const string NonOrchestrator = "nonOrchestrator";

    internal static readonly string[] OwnerNames =
        [WorkerModel, WorkerBuildTest, Evidence, Repair, Gate, Conductor, NonOrchestrator];
}
