using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class StorageRetentionReceiptTests
{
    [Xunit.Fact]
    public async Task AppendsRetainedByteTotalsToSweepDetailAndPayload()
    {
        using var fixture = new RetentionReclaimFixture();
        var store = new SqliteRunEventStore(Path.Combine(fixture.OrchestratorDirectory, "run-events.db"));
        var retainedBytes = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["count-bound"] = 320,
            ["protected-attempt"] = 4_294_967_296,
            ["referenced-artifact"] = 0,
            ["owner-unresolved-or-ambiguous"] = 17,
            ["sweep-incomplete"] = 0
        };
        var result = new StorageRetentionResult(
            WorkerArtifactsDeleted: 0,
            WorkerLogsCompressed: 0,
            SuccessfulTrxReceiptsWritten: 0,
            AcceptanceArtifactsDeleted: 0,
            PromptArtifactsDeleted: 0,
            GoalJournalsArchived: 0,
            SweepId: "receipt-with-retained-bytes",
            Decisions: [])
        {
            RetainedBytesByReason = retainedBytes
        };

        RunEventMaintenanceCadence.AppendArtifactRetentionReceipt(store, result, RetentionReclaimFixture.Now);

        var receipt = Assert.IsType<RunEventRecord>(await store.ReadLatestAsync(
            RunEventTypes.EvidenceRetention,
            RunEventMaintenanceCadence.ArtifactRetentionOperation));
        Assert.EndsWith(
            " actions= reasons= retainedBytesByReason=count-bound:320,owner-unresolved-or-ambiguous:17," +
            "protected-attempt:4294967296,referenced-artifact:0,sweep-incomplete:0",
            receipt.Detail,
            StringComparison.Ordinal);
        using var payload = JsonDocument.Parse(receipt.PayloadJson);
        var totals = payload.RootElement.GetProperty("retainedBytesByReason");
        Assert.Equal(retainedBytes.Count, totals.EnumerateObject().Count());
        foreach (var (reason, bytes) in retainedBytes)
        {
            Assert.Equal(bytes, totals.GetProperty(reason).GetInt64());
        }
    }
}
