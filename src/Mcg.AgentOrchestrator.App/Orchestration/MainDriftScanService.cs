using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainDriftScanService(
    MainDriftReceiptStore store,
    string conductEventsLogPath,
    Func<GoalId, string?> resolveWorktree,
    Func<GoalId, string, string> resolveGoalRevision,
    Func<GoalId, string, string, string, MainDriftReceipt> scan)
{
    internal const string EventKind = "main-drift-scan";

    private static readonly ConditionalWeakTable<ConductorBatchLoop, MainDriftScanService> Services = new();
    private readonly object _gate = new();
    private Task<PostLandingCanaryDisposition>? _task;
    private string? _lastScheduledMain;

    internal static bool ScheduleForTick(ConductorBatchLoop loop, OrchestratorWorkspace? workspace,
        IEnumerable<Goal> goals, CanaryLoopDrain drain)
    {
        // The trigger reads the local ref only. Worktree and receipt I/O belong to the scan task.
        if (workspace is null || !GitRefFileResolver.TryResolve(workspace.ExecutionDirectory,
                $"refs/heads/{workspace.IntegrationBranch}", out var mainRevision))
            return false;

        var service = Services.GetValue(loop, _ => ForWorkspace(workspace));
        return service.TryStart(mainRevision, goals.Where(goal => !goal.IsTerminal).Select(goal => goal.Id), drain)
            is not null;
    }

    internal static MainDriftScanService ForWorkspace(OrchestratorWorkspace workspace) => new(
        new MainDriftReceiptStore(workspace.OrchestratorDirectory), workspace.ConductEventsLogPath,
        id => GoalWorktrees.TryResolve(workspace.ExecutionDirectory, id),
        (id, worktree) => GoalWorktrees.ResolveRequiredRef(worktree, $"refs/heads/{GoalWorktrees.BranchName(id)}"),
        new MainDriftScanner().Scan);

    internal Task<PostLandingCanaryDisposition>? TryStart(string mainRevision, IEnumerable<GoalId> inFlightGoals,
        CanaryLoopDrain drain)
    {
        lock (_gate)
        {
            if (_task is { IsCompleted: false } || mainRevision == _lastScheduledMain)
                return null;

            // The kernel's goal collection is live. Capture only IDs before returning to the tick.
            var snapshot = inFlightGoals.ToArray();
            _task = Task.Run(() =>
            {
                try { ScanAll(mainRevision, snapshot); }
                catch (Exception ex) { LogScanFailure(mainRevision, null, ex); }
                return PostLandingCanaryDisposition.NotTriggered;
            });
            _lastScheduledMain = mainRevision;
            drain.Track(_task);
            return _task;
        }
    }

    private void ScanAll(string mainRevision, IReadOnlyList<GoalId> inFlightGoals)
    {
        foreach (var goalId in inFlightGoals)
        {
            try
            {
                var worktree = resolveWorktree(goalId);
                if (worktree is null)
                {
                    store.Remove(goalId);
                    continue;
                }

                var goalRevision = resolveGoalRevision(goalId, worktree);
                var previous = store.Read(goalId);
                if (previous is not null && previous.MainRevision == mainRevision && previous.GoalRevision == goalRevision)
                    continue;

                store.Write(scan(goalId, worktree, mainRevision, goalRevision));
            }
            catch (Exception ex)
            {
                LogScanFailure(mainRevision, goalId, ex);
            }
        }

        var inFlightIds = inFlightGoals.ToHashSet();
        foreach (var goalId in store.ListGoalIds())
        {
            if (inFlightIds.Contains(goalId))
                continue;

            try { store.Remove(goalId); }
            catch (Exception ex) { LogScanFailure(mainRevision, goalId, ex); }
        }
    }

    private void LogScanFailure(string mainRevision, GoalId? goalId, Exception exception)
    {
        try
        {
            var message = exception.Message;
            if (message.Length > 200)
                message = message[..200];

            new ConductEventLogWriter(conductEventsLogPath).Append(EventKind, goalId?.Value,
                $"result=scan-failed main={mainRevision} reason={exception.GetType().Name}: {message}");
        }
        catch { /* A conduct log failure must not fault the tracked drain task. */ }
    }
}
