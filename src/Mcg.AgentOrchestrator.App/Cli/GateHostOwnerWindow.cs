namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed record GateHostOwnerWindow(string Id, string Kind, DateTimeOffset? Start, DateTimeOffset? End,
    GateHostOwnerWindowSplit Split, int? ConductorPid = null);
