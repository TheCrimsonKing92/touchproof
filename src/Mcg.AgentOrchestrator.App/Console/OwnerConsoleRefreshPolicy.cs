using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// The board and question reads share a policy observation made on the refresh worker.
internal sealed class OwnerConsoleRefreshPolicy(Func<ConductorAutonomyPolicy> read, OwnerConsoleRefreshTimings timings)
{
    private ConductorAutonomyPolicy? _current;

    internal ConductorBoardFillMode? Observe()
    {
        ConductorAutonomyPolicy? policy;
        try { policy = timings.Time("board-fill-mode", read); }
        catch { policy = null; } // Preserve the status and Author defaults when policy is unavailable.
        Volatile.Write(ref _current, policy);
        return policy?.BoardFillMode;
    }

    internal bool IsAuthorEnabled() => Volatile.Read(ref _current)?.Features.Author ?? true;
}
