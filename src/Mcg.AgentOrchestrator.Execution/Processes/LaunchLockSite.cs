namespace Mcg.AgentOrchestrator.Infrastructure;

internal readonly record struct LaunchLockSite(string Site, string Git, string Shape = "-");
