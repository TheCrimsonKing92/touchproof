using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class CollaborationItemStoreSummaryReadTests : IDisposable
{
    private readonly string _directory = SharedTestSupport.CreateTempDirectory();

    [Fact]
    public async Task SummaryQueueSkipsLargePayloadsAndKeepsTheExistingOrdering()
    {
        var store = CollaborationItemStore.ForDirectory(_directory);
        var payload = new string('x', 100 * 1024);
        await using (var connection = store.OpenConnection())
        await using (var insert = connection.CreateCommand())
        {
            insert.CommandText = """
                WITH RECURSIVE items(i) AS (VALUES (1) UNION ALL SELECT i + 1 FROM items WHERE i < 500)
                INSERT INTO collaboration_items (id, type, goal_id, status, subject, body, raised_at)
                SELECT printf('%04d', i), CASE i % 3 WHEN 0 THEN 'Decision' WHEN 1 THEN 'Verify' ELSE 'Clarification' END,
                       'goal', CASE i % 2 WHEN 0 THEN 'Delivered' ELSE 'Raised' END,
                       'Large payload', $body, strftime('%Y-%m-%dT%H:%M:%SZ', '2026-01-01', '+' || i || ' seconds')
                FROM items
                """;
            insert.Parameters.AddWithValue("$body", payload);
            await insert.ExecuteNonQueryAsync();
        }
        await store.RaiseAsync(CollaborationItemType.Notice, "goal", "Outside queue", payload);
        await store.RaiseAsync(CollaborationItemType.Decision, "other", "Resolved", payload, "resolved");
        Assert.True(await store.TryResolveAsync("resolved", "operator answer"));

        Assert.DoesNotContain("body", CollaborationItemStore.AttentionQueueSummarySql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("answer_history_json", CollaborationItemStore.AttentionQueueSummarySql, StringComparison.OrdinalIgnoreCase);
        Assert.Null(typeof(CollaborationItemSummary).GetProperty(nameof(CollaborationItem.Body)));
        var summaryQueue = await ((ICollaborationItemStore)store).GetAttentionQueueSummaryAsync();
        Assert.Equal(500, summaryQueue.Count);
        Assert.Equal("0003", summaryQueue[0].Id);
        Assert.Equal("0499", summaryQueue[^1].Id);

        var fullQueue = await store.GetAttentionQueueAsync();
        Assert.Equal(fullQueue.Select(item => item.Id), summaryQueue.Select(item => item.Id));
        Assert.Equal(payload.Length, fullQueue[0].Body.Length);
        Assert.Equal(501, (await store.ListSummariesAsync("goal")).Count);
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_directory);
}
