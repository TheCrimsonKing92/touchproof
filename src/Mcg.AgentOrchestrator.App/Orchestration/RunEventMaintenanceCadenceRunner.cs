using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Owned by one loop generation. The tick never joins its background run; command exit joins.
internal sealed class RunEventMaintenanceCadenceRunner(
    string conductEventsLogPath,
    Action cadenceOperation,
    Func<bool>? shouldStart = null,
    Func<DateTimeOffset>? utcNow = null)
{
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    private Task? _currentRun;

    internal static RunEventMaintenanceCadenceRunner ForWorkspace(OrchestratorWorkspace workspace,
        bool archivedSnapshotCompressionEnabled, Func<long?>? treeOutputStoreMaxBytes = null) =>
        new(workspace.ConductEventsLogPath,
            () => RunEventMaintenanceCadence.TryRunIfDue(
                workspace.RunEventStorePath, workspace.ConductEventsLogPath, workspace: workspace,
                archivedSnapshotCompressionEnabled: archivedSnapshotCompressionEnabled,
                treeOutputStoreMaxBytes: treeOutputStoreMaxBytes?.Invoke()),
            () => !RunEventMaintenanceCadence.IsKnownFresh(workspace.RunEventStorePath, DateTimeOffset.UtcNow));

    internal Task? CurrentRun
    {
        get { lock (_gate) return _currentRun; }
    }

    internal async Task WaitForCurrentRunAsync()
    {
        // Command exit owns this join, after the loop has stopped scheduling new runs.
        // Do not hold the scheduling lock while waiting for background IO to finish.
        var run = CurrentRun;
        try
        {
            if (run is not null)
                await run.ConfigureAwait(false);
        }
        catch (Exception ex) { ReportFailure(ex); }
    }

    internal bool OnTick()
    {
        lock (_gate)
        {
            if (_currentRun is { IsCompleted: false })
                return false;

            // Observe every finished task before replacing it, including any unexpected fault.
            if (_currentRun is not null)
                _ = _currentRun.Exception;
            _currentRun = null;

            if (shouldStart is not null && !shouldStart())
                return false;

            var snapshotWork = GoalSnapshotByteAccounting.TrackDeferredSnapshotWork();
            _currentRun = Task.Run(() =>
            {
                using var observation = snapshotWork;
                var startedAt = _utcNow();
                TryAppendJournal("storage-retention-sweep-started", "STORAGE_RETENTION_SWEEP_STARTED");
                var outcome = "failed";
                try
                {
                    cadenceOperation();
                    outcome = "completed";
                }
                catch (Exception ex)
                {
                    ReportFailure(ex);
                }
                finally
                {
                    var elapsedMs = ((long)(_utcNow() - startedAt).TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
                    TryAppendJournal("storage-retention-sweep-completed",
                        $"STORAGE_RETENTION_SWEEP_COMPLETED elapsedMs={elapsedMs} outcome={outcome}");
                }
            });
            return true;
        }
    }

    private void ReportFailure(Exception ex)
    {
        var message = string.IsNullOrWhiteSpace(ex.Message)
            ? "none"
            : ex.Message.ReplaceLineEndings(" ").Replace(' ', '_');
        var line = $"RUN_EVENTS_MAINTENANCE_FAILED exception={ex.GetType().Name} message={message}";
        TryAppendJournal("run-events-maintenance-failed", line);
        try { Console.WriteLine(line); }
        catch { /* A closed output stream must not fault the maintenance task. */ }
    }

    private void TryAppendJournal(string eventKind, string detail)
    {
        try
        {
            // Writer construction can perform IO too; keep it on the background thread.
            new ConductEventLogWriter(conductEventsLogPath).Append(eventKind, null, detail);
        }
        catch
        {
            // Match the cadence's best-effort journal contract.
        }
    }
}
