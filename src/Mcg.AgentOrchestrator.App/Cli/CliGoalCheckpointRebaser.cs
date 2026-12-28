using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

/// <summary>Releases committed dispatch recovery and adopts authoritative stored checkpoint state.</summary>
internal static class CliGoalCheckpointRebaser
{
    internal static bool Apply(AgentOrchestratorKernel checkpoint, GoalSnapshotSaveResult result)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(result);

        var id = new GoalId(result.GoalId);
        if (checkpoint.RefreshState.TerminalWrites.TryGetValue(id, out var staged))
        {
            if (result.Disposition is GoalSnapshotSaveDisposition.Saved or GoalSnapshotSaveDisposition.Merged)
                checkpoint.RefreshState.CompleteTerminalWrite(id);
            else if (result.Disposition == GoalSnapshotSaveDisposition.Skipped && result.PersistedSnapshot is { } stored)
                checkpoint.RefreshState.RebaseTerminalWrite(stored, Goal.FromSnapshot(staged.Current));
            return false;
        }

        if (result.Disposition is GoalSnapshotSaveDisposition.Saved or GoalSnapshotSaveDisposition.Merged)
            checkpoint.ReleaseDispatchStartRecovery(new GoalId(result.GoalId));

        if (result.PersistedSnapshot is null ||
            result.Disposition is not (GoalSnapshotSaveDisposition.Merged or GoalSnapshotSaveDisposition.Skipped))
        {
            return false;
        }

        // A merge/skip means the store, not the submitted tick snapshot, is authoritative. Keeping
        // the old aggregate alive lets the following tick repeat a side effect for a task that the
        // merged row has already advanced (for example, redispatching a manually verified Tester).
        var persisted = result.PersistedSnapshot with { CapturedPendingTimeline = null };
        if (result.PersistedHumanInputRequests is null)
        {
            checkpoint.ReplaceGoalWithSnapshot(persisted);
        }
        else
        {
            checkpoint.ReplaceGoalStateWithSnapshot(
                persisted,
                result.PersistedHumanInputRequests);
        }
        // The runner evicts terminal aggregates immediately after applying durable outcomes.
        if (result.Disposition == GoalSnapshotSaveDisposition.Skipped)
            checkpoint.RefreshState.TryStageEviction(persisted, checkpoint.GetGoal(id));
        return true;
    }
}
