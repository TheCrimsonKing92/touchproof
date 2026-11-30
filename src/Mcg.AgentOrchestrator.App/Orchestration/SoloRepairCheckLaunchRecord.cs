namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record SoloRepairCheckLaunchRecord(Guid LaunchId, DateTimeOffset? StartedAt = null,
    int? ExitCode = null, DateTimeOffset? ExitedAt = null);
