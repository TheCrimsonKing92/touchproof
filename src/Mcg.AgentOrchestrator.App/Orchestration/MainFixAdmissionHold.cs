using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainFixAdmissionHold
{
    internal const string ReasonCode = "main-fix-pending";
    internal const string HoldReason = "Main-fix intent is holding new acceptance admission.";
    private static readonly MainFixAdmissionHold None = new(false);

    private MainFixAdmissionHold(bool held) => Held = held;

    internal bool Held { get; }

    internal static IOperatorIntentStore? CreateReader(OrchestratorWorkspace? workspace) =>
        workspace is null ? null : new SqliteOperatorIntentStore(
            Path.Combine(workspace.OrchestratorDirectory, SqliteOperatorIntentStore.DatabaseFileName),
            workspace.LogDirectory, readOnly: true);

    internal static (MainFixAdmissionHold Hold, List<string> IntentLines) ServiceTick(
        IOperatorIntentStore? store, DateTimeOffset now, int tick,
        Func<List<string>>? serviceWorkspaceIntents, Action<string> emit, Progress? progress = null)
    {
        string[] eligibleIds = store is null ? [] : ObserveEligible(store, now, emit);
        var lines = serviceWorkspaceIntents?.Invoke() ?? [];

        // A fix applied during this tick still holds admission. Only rejection releases its contribution.
        if (store is null || !eligibleIds.Any(id =>
            serviceWorkspaceIntents is null || !WasRejected(store, id, emit)))
        {
            return (None, lines);
        }

        if (progress is null || progress.TryRecord(tick))
            emit($"ADMISSION tick={tick} result=held reason={ReasonCode}");
        return (new MainFixAdmissionHold(true), lines);
    }

    // Relaunch drain passes can revisit a tick. Keep progress tracking separate from eligibility.
    internal sealed class Progress
    {
        private int? _lastReportedTick;

        internal bool TryRecord(int tick)
        {
            if (_lastReportedTick == tick)
                return false;

            _lastReportedTick = tick;
            return true;
        }
    }

    private static string[] ObserveEligible(IOperatorIntentStore store, DateTimeOffset now, Action<string> emit)
    {
        var bound = ConductorDriver.DefaultNoTickAcceptancePollTimeout;
        try
        {
            return store.ListUnfinishedByVerbAsync(OperatorIntentScopes.Workspace, OperatorIntentVerbs.MainFix)
                .GetAwaiter().GetResult()
                .Where(intent => now - intent.CreatedAt <= bound)
                .Select(intent => intent.Id)
                .ToArray();
        }
        catch (Exception ex)
        {
            emit($"MAIN_FIX_HOLD_READ_FAILED reason={ConductorDiagnosticText.BoundSingleLine(ex.Message)}");
            return [];
        }
    }

    private static bool WasRejected(IOperatorIntentStore store, string id, Action<string> emit)
    {
        try
        {
            return store.GetAsync(id).GetAwaiter().GetResult()?.Status == OperatorIntentStatus.Rejected;
        }
        catch (Exception ex)
        {
            // This observation was already bounded by the persisted submission time.
            emit($"MAIN_FIX_HOLD_READ_FAILED reason={ConductorDiagnosticText.BoundSingleLine(ex.Message)}");
            return false;
        }
    }
}
