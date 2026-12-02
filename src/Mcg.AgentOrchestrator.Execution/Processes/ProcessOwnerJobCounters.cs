namespace Mcg.AgentOrchestrator.Infrastructure;

// Counts are cumulative over the job lifetime, including members that already exited.
internal readonly record struct ProcessOwnerJobCounters(
    ulong CpuTicks, ulong ProcessesCreated, ulong ReadBytes, ulong WriteBytes, uint ActiveProcesses);
