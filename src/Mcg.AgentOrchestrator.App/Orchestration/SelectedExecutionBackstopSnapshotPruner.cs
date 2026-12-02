using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record SelectedExecutionBackstopSnapshotPrunePlan(
    int SnapshotRows,
    long SnapshotPayloadBytes,
    long? RetainedSequence,
    int PrunableRows,
    long PrunablePayloadBytes)
{
    internal bool NothingToPrune => PrunableRows == 0;
}

internal sealed class SelectedExecutionBackstopSnapshotPruner(SqliteRunEventStore events)
{
    internal async Task<SelectedExecutionBackstopSnapshotPrunePlan> BuildAsync()
    {
        var stats = await events.MeasureEventTypeAsync(SelectedExecutionBackstopStore.EventType).ConfigureAwait(false);
        return new(stats.Rows, stats.PayloadBytes, stats.MaxSequence,
            Math.Max(0, stats.Rows - 1), stats.PayloadBytes - stats.LatestPayloadBytes);
    }

    internal async Task<(SelectedExecutionBackstopSnapshotPrunePlan Plan, RunEventTypePruneResult Result)> ApplyAsync(
        Action<RunEventTypePruneBatch>? batchCommitted = null)
    {
        var plan = await BuildAsync().ConfigureAwait(false);
        if (plan.NothingToPrune || plan.RetainedSequence is not { } cutoff)
            return (plan, default);

        var result = await events.PruneEventTypeBeforeAsync(
            SelectedExecutionBackstopStore.EventType, cutoff, batchCommitted: batchCommitted).ConfigureAwait(false);
        return (plan, result);
    }
}
