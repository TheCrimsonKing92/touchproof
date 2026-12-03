using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class RunEventTypePruneTests
{
    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task PrunesOnlyMatchingRowsBelowCutoffInBoundedBatches()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var events = fixture.Events;
        var otherBefore = await events.AppendAsync(new("other", null, null, null, null, "{}"));
        var eligible = new List<RunEventRecord>();
        foreach (var payload in new[] { "\"café\"", "\"雪\"", null, "\"🎉\"", "{}" })
            eligible.Add(await events.AppendAsync(new("target", null, null, null, null, payload)));

        var cutoff = await events.AppendAsync(new("target", null, null, null, null, "{}"));
        var otherAfter = await events.AppendAsync(new("other", null, null, null, null, "{}"));
        var targetAfter = await events.AppendAsync(new("target", null, null, null, null, "{}"));

        var batches = new List<RunEventTypePruneBatch>();
        var result = await events.PruneEventTypeBeforeAsync("target", cutoff.Sequence, batchSize: 2, batchCommitted: batches.Add);

        Assert.Equal(new[] { 2, 2, 1 }, batches.Select(batch => batch.RowsDeleted));
        var expectedBytes = eligible.Sum(row => (long)Encoding.UTF8.GetByteCount(row.PayloadJson ?? ""));
        Assert.Equal(expectedBytes, batches.Sum(batch => batch.PayloadBytes));
        Assert.Equal(new RunEventTypePruneResult(5, expectedBytes, 3), result);
        Assert.Equal(new[] { otherBefore, cutoff, otherAfter, targetAfter }, await events.ReadSinceAsync());
    }
}
