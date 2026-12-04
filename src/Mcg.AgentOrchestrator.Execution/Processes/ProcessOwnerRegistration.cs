using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record ProcessOwnerRegistration(long Id, ProcessOwnerKind Owner, SafeFileHandle? Handle, string? JobName,
    int DispatchPid, string? HeartbeatPath, bool Existing)
{
    internal bool RetireWhenEmpty { get; set; }
    internal ProcessOwnerJobCounters? Final { get; set; }
}
