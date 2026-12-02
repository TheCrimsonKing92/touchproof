namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class ProcessOwnerScope : IDisposable
{
    private static readonly AsyncLocal<ProcessOwnerScope?> CurrentScope = new();
    private readonly ProcessOwnerScope? _previous;

    private ProcessOwnerScope(ProcessOwnerKind owner, string? heartbeatPath, int dispatchPid)
    {
        _previous = CurrentScope.Value;
        Owner = owner;
        HeartbeatPath = heartbeatPath;
        DispatchPid = dispatchPid;
        CurrentScope.Value = this;
    }

    internal static ProcessOwnerScope? Current => CurrentScope.Value;
    internal ProcessOwnerKind Owner { get; }
    internal string? HeartbeatPath { get; }
    internal int DispatchPid { get; }

    internal static ProcessOwnerScope Begin(ProcessOwnerKind owner, string? heartbeatPath = null, int dispatchPid = 0) =>
        new(owner, heartbeatPath, dispatchPid);

    public void Dispose() => CurrentScope.Value = _previous;
}
